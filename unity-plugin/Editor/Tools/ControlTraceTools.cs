#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.SceneManagement;
#if UNITY_MCP_HAS_UGUI
using UnityEngine.UI;
#endif
using Map = System.Collections.Generic.Dictionary<string, object>;
using Object = UnityEngine.Object;

namespace UnityMCP
{
    internal static class ControlTraceTools
    {
        [MCPTool("trace_control", Description = "Trace a uGUI Button from a screen point, handle, label or selection to hit blockers, CanvasGroups, onClick listeners, prefab overrides, source and related buttons.",
            Details = "Read-only. With x/y alone, trace the first hit's pointer-click Button. Add target or label to trace that intended button even if another object covers it. Without coordinates use a target handle, exact label or selection. Children resolve to the nearest Button. Duplicate labels or names return candidate handles. Layers run from the current button to its prefab sources. Listener fields can come from different layers. includeRuntime inspects AddListener registrations where available. Neither a hit nor a registration proves execution.",
            ReadOnly = true, Tags = new[] { "ui/ugui", "observability" })]
        [MCPParam("target", JsonSchema = ReflectionTools.TargetSchema, Description = "Button or child object handle, e.g. {instanceId:123}, globalId or /Canvas/Menu/Continue.")]
        [MCPParam("label", Description = "Exact case-sensitive legacy Text or TextMeshProUGUI label in loaded scenes, including inactive controls.")]
        [MCPParam("x", Type = "number", Description = "Point to hit-test with y, alone or alongside target or label.")]
        [MCPParam("y", Type = "number", Description = "Point y in the requested coordinate space.")]
        [MCPParam("space", EnumValues = new[] { "screen", "image", "viewport" }, Description = "screen (pixels from bottom left, default), image (pixels from top left), viewport (0–1 from bottom left).")]
        [MCPParam("includeRuntime", Type = "boolean", Description = "Inspect up to eight non-persistent onClick callbacks via Unity internals, without invoking them. Default false.")]
        [MCPParam("offset", Type = "number", Description = "First persistent listener index, default 0.")]
        [MCPParam("limit", Type = "number", Description = "Persistent listeners per page, 1–8 (default 4).")]
        internal static object Trace(Map args)
        {
#if !UNITY_MCP_HAS_UGUI
            return ToolError.NotSupported("Install com.unity.ugui to trace a uGUI Button.");
#else
            int offset = ToolRegistry.GetInt(args, "offset");
            int limit = ToolRegistry.GetInt(args, "limit", 4);
            if (offset < 0 || limit < 1 || limit > 8)
                return ToolError.InvalidArgs("Use offset >= 0 and limit between 1 and 8.");
            var scan = new SceneScan();
            bool point = args.ContainsKey("x") || args.ContainsKey("y");
            if (!point && args.ContainsKey("space")) return ToolError.InvalidArgs("Pass both x and y with space.");
            Button button = null;
            if (!point || args.ContainsKey("target") || args.ContainsKey("label"))
            {
                var error = Resolve(args, scan, out button);
                if (error != null) return error;
            }
            Map hit = null;
            if (point)
            {
                hit = TracePoint(args, ref button);
                if (hit.ContainsKey("error")) return hit;
            }
            var result = Describe(button, offset, limit, out var receivers);
            if (result.ContainsKey("error")) return result;
            if (hit != null) result["hitTest"] = hit;
            result["interaction"] = Interaction(button);
            if (ToolRegistry.GetBool(args, "includeRuntime")) result["runtimeListeners"] = RuntimeListeners(button.onClick);
            if (!scan.Started) scan.Read(null, null, null);
            result["related"] = scan.Related(button, receivers);
            return result;
#endif
        }

#if UNITY_MCP_HAS_UGUI
        internal const string CallsPath = "m_OnClick.m_PersistentCalls.m_Calls";
        const int LayerLimit = 12;

        internal static Map TracePoint(Map args, ref Button button)
        {
            if (!ScreenCoords.TryParseSpace(ToolRegistry.GetString(args, "space"), out var space, out var error))
                return ToolError.InvalidArgs(error);
            var size = ScreenGeometry.GetScreenSize(out var source);
            var p = new Vector2(ToolRegistry.GetFloat(args, "x", float.NaN), ToolRegistry.GetFloat(args, "y", float.NaN));
            var screen = ScreenCoords.ToScreen(p, space, size.x, size.y);
            if (!ScreenCoords.IsOnScreen(screen, size.x, size.y))
                return ToolError.InvalidArgs("Pass both x and y within the Game view in the requested space.");

            var ray = UiHitTester.Test(screen, button != null ? button.gameObject : null);
            var hit = UiHitTester.ToJson(ray, maxHits: 8);
            hit["screenSize"] = new Map { ["width"] = size.x, ["height"] = size.y, ["source"] = source };
            hit["truncated"] = ray.Facts.Hits.Count > 8;
            var receiver = ray.ClickReceiver != null ? ray.ClickReceiver.GetComponent<Button>() : null;
            if (receiver != null && !receiver.isActiveAndEnabled) receiver = null;
            if (button == null) button = receiver;
            if (button == null)
                return ToolError.Make("NO_BUTTON_RECEIVER", "The first hit has no active uGUI Button click handler.",
                    "Inspect hitTest or add target or label to trace a covered button.", false, new Map { ["hitTest"] = hit });
            hit["buttonIsClickReceiver"] = receiver == button;
            if (receiver != null && receiver != button) hit["otherButton"] = ObjectRefResolver.Describe(receiver);
            return hit;
        }

        static Map Interaction(Button button)
        {
            var groups = new List<object>();
            var result = new Map {
                ["isInteractable"] = button.IsInteractable(), ["canvasGroups"] = groups,
                ["targetGraphic"] = ObjectRefResolver.Describe(button.targetGraphic)
            };
            if (button.targetGraphic != null) result["raycastTarget"] = button.targetGraphic.raycastTarget;
            // Group inheritance can end before the first inactive ancestor.
            bool inherit = true;
            for (var t = button.transform; t != null; t = t.parent)
            {
                if (!t.gameObject.activeSelf && !result.ContainsKey("inactiveObject"))
                    result["inactiveObject"] = UiHitTester.Lite(t.gameObject);
                if (!inherit) continue;
                foreach (var group in t.GetComponents<CanvasGroup>())
                {
                    if (!group.enabled) continue;
                    if (groups.Count == 12) { result["groupsTruncated"] = true; inherit = false; break; }
                    groups.Add(new Map {
                        ["group"] = ObjectRefResolver.Describe(group), ["interactable"] = group.interactable,
                        ["blocksRaycasts"] = group.blocksRaycasts, ["alpha"] = group.alpha,
                        ["ignoreParentGroups"] = group.ignoreParentGroups
                    });
                    if (group.ignoreParentGroups) inherit = false;
                }
            }
            return result;
        }

        // Read the current registrations only. Calling PrepareInvoke would
        // rebuild UnityEvent's cached execution list and mix in persistent calls.
        static Map RuntimeListeners(Button.ButtonClickedEvent click)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var unknown = new Map { ["status"] = "unknown", ["reason"] = "Unknown UnityEvent layout." };
            try
            {
                var calls = typeof(UnityEventBase).GetField("m_Calls", flags)?.GetValue(click);
                if (!(calls?.GetType().GetField("m_RuntimeCalls", flags)?.GetValue(calls) is System.Collections.IList list))
                    return unknown;
                var entries = new List<object>();
                var result = new Map {
                    ["status"] = "observedRegistrations", ["registrations"] = list.Count,
                    ["callbacks"] = entries, ["truncated"] = false
                };
                for (int i = 0; i < list.Count; i++)
                {
                    if (entries.Count == 8) { result["truncated"] = true; break; }
                    var call = list[i];
                    if (!(call?.GetType().GetField("Delegate", flags)?.GetValue(call) is UnityAction action))
                        return unknown;
                    foreach (var callback in action.GetInvocationList())
                    {
                        if (entries.Count == 8) { result["truncated"] = true; break; }
                        var method = callback.Method;
                        var entry = new Map {
                            ["registration"] = i, ["method"] = method.Name, ["declaringType"] = method.DeclaringType?.FullName,
                            ["static"] = method.IsStatic, ["signature"] = method.ToString()
                        };
                        if (callback.Target is Object target)
                        {
                            if (target == null) entry["destroyedTarget"] = true;
                            else
                            {
                                entry["target"] = ObjectRefResolver.Describe(target);
                                AddSource(entry, target, method);
                            }
                        }
                        entries.Add(entry);
                    }
                }
                return result;
            }
            catch (Exception e) { unknown["reason"] = e.GetType().Name; return unknown; }
        }

        static Map Resolve(Map args, SceneScan scan, out Button button)
        {
            button = null;
            Object target;
            if (args.TryGetValue("label", out var label))
            {
                if (args.ContainsKey("target") || !(label is string text) || string.IsNullOrWhiteSpace(text))
                    return ToolError.InvalidArgs("Supply one nonempty label or one target.");
                return scan.Read(text, null, null).Unique(out button);
            }
            if (args.TryGetValue("target", out var raw))
            {
                var h = ObjectRefResolver.ParseHandle(raw);
                if (h.IsEmpty) return ToolError.InvalidArgs("Expected a target handle.");
                if (h.GlobalId == null && !h.InstanceId.HasValue && h.Guid == null &&
                    (h.AssetPath == null || h.Kind == "assetPathOrName"))
                    return scan.Read(null, h.Name, h.HierarchyPath).Unique(out button);
                target = ObjectRefResolver.Resolve(h, out var reason);
                if (target == null)
                    return ToolError.Make(ToolErrorCodes.ObjectNotFound, "Could not resolve target. " + reason);
            }
            else target = Selection.activeGameObject;
            var go = target as GameObject ?? (target as Component)?.gameObject;
            if (go != null) button = go.GetComponentInParent<Button>(true);
            return button != null ? null : ToolError.InvalidArgs("Select a uGUI Button or its child, or provide target or label.");
        }

        // Bound both the search and reverse lookup. Never accept a singleton found
        // in a partial scan as a unique label. ID-based traces can still proceed.
        sealed class SceneScan
        {
            const int NodeLimit = 20000, ButtonLimit = 512, ResultLimit = 8;
            readonly List<Button> buttons = new List<Button>();
            readonly HashSet<Button> matches = new HashSet<Button>();
            int visited;
            bool incomplete, buttonsOmitted;
            public bool Started { get; private set; }

            public SceneScan Read(string label, string name, string path)
            {
                Started = true;
                string leaf = path?.Substring(path.LastIndexOf('/') + 1);
                for (int i = 0; i < SceneManager.sceneCount; i++)
                {
                    var scene = SceneManager.GetSceneAt(i);
                    if (!scene.isLoaded) continue;
                    if (scene.rootCount > NodeLimit) { incomplete = true; break; }
                    foreach (var root in scene.GetRootGameObjects())
                    {
                        for (var t = root.transform; t != null; t = Next(t))
                        {
                            if (++visited > NodeLimit) { incomplete = true; return this; }
                            if (t.TryGetComponent<Button>(out var b))
                            {
                                if (buttons.Count < ButtonLimit) buttons.Add(b);
                                else buttonsOmitted = true;
                            }
                            if (label != null ? MatchesLabel(t, label) :
                                path != null ? t.name == leaf && ObjectRefResolver.HierarchyPath(t.gameObject) == path :
                                name != null && t.name == name)
                            {
                                var owner = t.GetComponentInParent<Button>(true);
                                if (owner != null) matches.Add(owner);
                            }
                        }
                    }
                }
                return this;
            }

            static Transform Next(Transform t)
            {
                if (t.childCount > 0) return t.GetChild(0);
                while (t.parent != null)
                {
                    int next = t.GetSiblingIndex() + 1;
                    t = t.parent;
                    if (next < t.childCount) return t.GetChild(next);
                }
                return null;
            }

            static bool MatchesLabel(Transform t, string value)
            {
                if (!t.TryGetComponent<Graphic>(out var graphic)) return false;
                string field = graphic is Text ? "m_Text" : null;
                for (var type = graphic.GetType(); field == null && type != null; type = type.BaseType)
                    if (type.FullName == "TMPro.TextMeshProUGUI") field = "m_text";
                if (field == null) return false;
                using var so = new SerializedObject(graphic);
                using var text = so.FindProperty(field);
                return text?.stringValue == value;
            }

            public Map Unique(out Button button)
            {
                button = null;
                if (!incomplete && matches.Count == 1) { button = matches.First(); return null; }
                return ToolError.Make(incomplete ? "CONTROL_SEARCH_INCOMPLETE" :
                    matches.Count == 0 ? ToolErrorCodes.ObjectNotFound : "AMBIGUOUS_CONTROL",
                    incomplete ? "Scene search reached its object limit." :
                    matches.Count == 0 ? "No matching uGUI Button in loaded scenes." : "Multiple uGUI Buttons match.",
                    "Select the intended control or pass its instanceId or globalId as target.", false,
                    new Map {
                        ["candidates"] = matches.Take(ResultLimit).Select(b => (object)ObjectRefResolver.Describe(b)).ToList(),
                        ["truncated"] = incomplete || matches.Count > ResultLimit
                    });
            }

            public Map Related(Button button, HashSet<(Object, string)> receivers)
            {
                var entries = new List<object>();
                // A second instance can call the same script on its own receiver.
                // Keep weaker type/name evidence separate from exact object matches.
                var otherReceivers = new List<object>();
                var methods = new HashSet<(Type, string)>(receivers.Select(r => (r.Item1.GetType(), r.Item2)));
                bool truncated = incomplete || buttonsOmitted;
                var source = PrefabUtility.GetCorrespondingObjectFromOriginalSource(button);
                if (source == null && EditorUtility.IsPersistent(button)) source = button;
                foreach (var b in buttons)
                {
                    if (b == button) continue;
                    bool sameSource = source != null && PrefabUtility.GetCorrespondingObjectFromOriginalSource(b) == source;
                    var click = b.onClick;
                    bool sameReceiver = false;
                    if (receivers.Count > 0 && click != null)
                    {
                        int count = click.GetPersistentEventCount();
                        if (count > 32) truncated = true;
                        for (int i = 0; i < Math.Min(count, 32); i++)
                        {
                            var target = click.GetPersistentTarget(i);
                            var method = click.GetPersistentMethodName(i);
                            if (receivers.Contains((target, method))) { sameReceiver = true; continue; }
                            if (target == null || !methods.Contains((target.GetType(), method))) continue;
                            if (otherReceivers.Count == ResultLimit) { truncated = true; continue; }
                            otherReceivers.Add(new Map {
                                ["button"] = ObjectRefResolver.Describe(b), ["index"] = i,
                                ["target"] = ObjectRefResolver.Describe(target), ["method"] = method
                            });
                        }
                    }
                    if (!sameSource && !sameReceiver) continue;
                    if (entries.Count == ResultLimit) { truncated = true; break; }
                    entries.Add(new Map { ["button"] = ObjectRefResolver.Describe(b),
                        ["sameOriginalPrefabButton"] = sameSource, ["sameTargetAndMethodName"] = sameReceiver });
                }
                return new Map { ["buttons"] = entries, ["otherReceivers"] = otherReceivers,
                    ["truncated"] = truncated, ["scope"] = "loadedScenesAndCurrentPage" };
            }
        }

        // A single call can inherit its receiver and argument yet override the
        // method. Keep leaf paths distinct and account for array size changes.
        static Map Describe(Button button, int offset, int limit, out HashSet<(Object, string)> receivers)
        {
            receivers = new HashSet<(Object, string)>();
            var layers = new List<object>();
            var listeners = new List<Map>();
            var seen = new HashSet<Button>();
            var current = button;
            int total = 0;
            while (current != null && layers.Count < LayerLimit && seen.Add(current))
            {
                var next = PrefabUtility.GetCorrespondingObjectFromSource(current);
                using var so = new SerializedObject(current);
                using var calls = so.FindProperty(CallsPath);
                if (calls == null || !calls.isArray)
                {
                    if (current == button) return ToolError.NotSupported("Cannot read the serialized Button.onClick layout.");
                    break;
                }
                int layer = layers.Count;
                var info = ObjectRefResolver.Describe(current);
                info["listenerCount"] = calls.arraySize;
                layers.Add(info);
                if (layer == 0) total = calls.arraySize;
                for (int i = offset; i < Math.Min(total, calls.arraySize) && i - offset < limit; i++)
                {
                    using var call = calls.GetArrayElementAtIndex(i);
                    if (layer == 0) listeners.Add(Listener(call, i, receivers));
                    var entry = listeners[i - offset];
                    if (entry.ContainsKey("addedAtLayer")) continue;
                    var fields = (Map)entry["sourceLayers"];
                    if (layer > 0 && !fields.ContainsKey("m_MethodName"))
                    {
                        using var previous = call.FindPropertyRelative("m_MethodName");
                        if (previous?.stringValue != (string)entry["method"])
                            entry["methodDiffersWithoutOverride"] = true;
                    }
                    foreach (var field in (List<string>)entry["fields"])
                    {
                        if (fields.ContainsKey(field)) continue;
                        using var property = call.FindPropertyRelative(field);
                        if (property == null) continue;
                        if (property.prefabOverride || next == null)
                            fields[field] = layer;
                    }
                    using var method = call.FindPropertyRelative("m_MethodName");
                    if (method != null && (method.prefabOverride || next == null))
                        ((List<object>)entry["methodHistory"]).Add(new Map {
                            ["layer"] = layer, ["method"] = method.stringValue, ["prefabOverride"] = method.prefabOverride
                        });
                }
                // New array elements have no corresponding leaf on the parent.
                for (int j = 0; j < listeners.Count; j++)
                {
                    if (offset + j < calls.arraySize) continue;
                    var entry = listeners[j];
                    if (entry.ContainsKey("addedAtLayer")) continue;
                    var fields = (Map)entry["sourceLayers"];
                    foreach (var field in (List<string>)entry["fields"])
                        if (!fields.ContainsKey(field)) fields[field] = layer - 1;
                    entry["addedAtLayer"] = layer - 1;
                }
                current = next;
            }
            foreach (var listener in listeners)
            {
                listener.Remove("fields");
                if (listener.ContainsKey("methodDiffersWithoutOverride"))
                    ((Map)listener["sourceLayers"]).Remove("m_MethodName");
            }
            var result = new Map {
                ["button"] = layers[0], ["activeInHierarchy"] = button.gameObject.activeInHierarchy,
                ["enabled"] = button.enabled, ["interactable"] = button.interactable,
                ["playMode"] = Application.isPlaying, ["frame"] = Time.frameCount,
                ["listeners"] = listeners.Cast<object>().ToList(), ["layers"] = layers,
                ["layersTruncated"] = current != null, ["listenerCount"] = total,
                ["execution"] = "unobserved", ["runtimeListeners"] = "unknown"
            };
            if (offset + listeners.Count < total) result["nextOffset"] = offset + listeners.Count;
            return result;
        }

        static readonly string[] Modes = { "dynamic", "void", "object", "int", "float", "string", "bool" };
        static readonly string[] Arguments = { null, null, "m_ObjectArgument", "m_IntArgument", "m_FloatArgument", "m_StringArgument", "m_BoolArgument" };

        internal static Map Listener(SerializedProperty call, int index, HashSet<(Object, string)> receivers)
        {
            using var target = call.FindPropertyRelative("m_Target");
            using var name = call.FindPropertyRelative("m_MethodName");
            using var modeProperty = call.FindPropertyRelative("m_Mode");
            using var state = call.FindPropertyRelative("m_CallState");
            Object receiver = target?.objectReferenceValue;
            string method = name?.stringValue;
            int mode = modeProperty?.intValue ?? -1;
            var fields = new List<string> { "m_Target", "m_MethodName", "m_Mode", "m_CallState" };
            var result = new Map {
                ["index"] = index, ["propertyPath"] = call.propertyPath, ["target"] = ObjectRefResolver.Describe(receiver),
                ["method"] = method, ["mode"] = mode >= 0 && mode < Modes.Length ? Modes[mode] : "unknown",
                ["callState"] = state == null ? "unknown" : ((UnityEventCallState)state.intValue).ToString(),
                ["fields"] = fields, ["sourceLayers"] = new Map(), ["methodHistory"] = new List<object>()
            };
            string argumentType = null;
            if (mode >= 2 && mode < Arguments.Length)
            {
                string field = "m_Arguments." + Arguments[mode];
                fields.Add(field);
                using var argument = call.FindPropertyRelative(field);
                if (argument != null)
                {
                    if (mode == 2) result["argument"] = ObjectRefResolver.Describe(argument.objectReferenceValue);
                    else if (mode == 5 && argument.stringValue.Length > 512)
                    {
                        result["argument"] = argument.stringValue.Substring(0, 512);
                        result["argumentTruncated"] = true;
                    }
                    else result["argument"] = ToolRegistry.SerializedPropertyToValue(argument);
                }
                if (mode == 2)
                {
                    const string typePath = "m_Arguments.m_ObjectArgumentAssemblyTypeName";
                    fields.Add(typePath);
                    using var type = call.FindPropertyRelative(typePath);
                    result["argumentType"] = argumentType = type?.stringValue;
                }
            }
            if (receiver != null && !string.IsNullOrEmpty(method)) receivers.Add((receiver, method));
            result["binding"] = Binding(receiver, method, mode, argumentType);
            return result;
        }

        static Map Binding(Object receiver, string name, int mode, string argumentType)
        {
            if (receiver == null) return new Map { ["status"] = "missingTarget" };
            if (string.IsNullOrEmpty(name)) return new Map { ["status"] = "missingMethodName" };
            try
            {
                Type[] signature;
                switch (mode)
                {
                    case 0:
                    case 1: signature = Type.EmptyTypes; break;
                    case 2:
                        var type = string.IsNullOrEmpty(argumentType) ? typeof(Object) :
                            ToolRegistry.FindType(argumentType.Split(',')[0]);
                        if (type == null) return new Map { ["status"] = "unknownArgumentType" };
                        signature = new[] { type };
                        break;
                    case 3: signature = new[] { typeof(int) }; break;
                    case 4: signature = new[] { typeof(float) }; break;
                    case 5: signature = new[] { typeof(string) }; break;
                    case 6: signature = new[] { typeof(bool) }; break;
                    default: return new Map { ["status"] = "unknownMode" };
                }
                var method = UnityEventBase.GetValidMethodInfo(receiver, name, signature);
                if (method == null || method.ReturnType != typeof(void) || method.ContainsGenericParameters)
                    return new Map { ["status"] = "noMatchingMethod" };
                var result = new Map {
                    ["status"] = "compiledCandidate", ["declaringType"] = method.DeclaringType.FullName,
                    ["assembly"] = method.Module.Assembly.GetName().Name, ["signature"] = method.ToString()
                };
                AddSource(result, receiver, method);
                return result;
            }
            catch (Exception e) { return new Map { ["status"] = "unresolved", ["reason"] = e.GetType().Name }; }
        }

#endif

        internal static void AddSource(Map result, Object receiver, MethodInfo method)
        {
            var script = receiver is MonoBehaviour behaviour ? MonoScript.FromMonoBehaviour(behaviour) :
                receiver is ScriptableObject asset ? MonoScript.FromScriptableObject(asset) : null;
            if (script != null && script.GetClass() == method.DeclaringType)
                result["source"] = Source(script, method.Name);
        }

        // Source may already differ from the loaded assembly. Search only the
        // receiver's own imported script and distinguish text from reflection.
        static Map Source(MonoScript script, string method)
        {
            string path = AssetDatabase.GetAssetPath(script);
            var result = new Map { ["path"] = path, ["evidence"] = "declaringScript" };
            if (!path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) return result;
            try
            {
                var file = new FileInfo(FileUtil.GetPhysicalPath(path));
                if (!file.Exists || file.Length > 512 * 1024) return result;
                var pattern = new Regex(@"\bvoid\s+@?" + Regex.Escape(method) + @"\s*\(",
                    RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));
                var lines = new List<object>();
                int start = 0, line = 1;
                string text = script.text;
                foreach (Match match in pattern.Matches(text))
                {
                    if (lines.Count == 4) { result["truncated"] = true; break; }
                    while (start < match.Index) if (text[start++] == '\n') line++;
                    lines.Add(line);
                }
                if (lines.Count != 0)
                {
                    result["evidence"] = "textCandidates";
                    result["candidateLines"] = lines;
                }
            }
            catch (Exception e) { result["unavailable"] = e.GetType().Name; }
            return result;
        }
    }
}
#endif
