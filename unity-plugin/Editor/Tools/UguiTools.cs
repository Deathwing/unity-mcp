// UguiTools — manage_ugui: build uGUI (Canvas) UI the way Unity's
// GameObject > UI menu does, from an agent.
//
//   create_canvas   Canvas + CanvasScaler + GraphicRaycaster (overlay/camera/
//                   world) and an EventSystem with the input module that matches
//                   Active Input Handling (InputSystemUIInputModule for the
//                   Input System, StandaloneInputModule for legacy input).
//   create_element  the real sub-hierarchies of DefaultControls /
//                   TMP_DefaultControls (button + label, slider fill/handle,
//                   dropdown template, scroll view viewport/content…), with
//                   TextMeshPro when its essential resources are imported and
//                   legacy Text otherwise; rect via anchor presets.
//   set_rect        anchors (presets or explicit), pivot, position, size,
//                   insets — keeping the visual rect like the inspector, or
//                   snapping onto the anchors (UguiRectMath).
//   layout          Horizontal/Vertical/Grid LayoutGroup, ContentSizeFitter,
//                   LayoutElement (add, configure, replace, remove).
//   wire_event / unwire_event / list_events   PERSISTENT UnityEvent listeners
//                   (UnityEventTools), i.e. what the inspector's "+" does —
//                   saved with the scene, fired by real clicks.
//
// Everything is scene authoring through the Undo API: one Ctrl+Z per call.
// Requires com.unity.ugui (UNITY_MCP_HAS_UGUI); without it every action is
// NOT_SUPPORTED with an install hint.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

using UnityEditor;
using UnityEditor.Events;

using UnityEngine;
using UnityEngine.Events;

#if UNITY_MCP_HAS_UGUI
using UnityEngine.EventSystems;
using UnityEngine.UI;
#endif

namespace UnityMCP
{
    internal static class UguiTools
    {
        public static readonly string[] Actions = { "create_canvas", "create_element", "set_rect", "layout", "wire_event", "unwire_event", "list_events" };

        public static readonly string[] ElementTypes =
        {
            "panel", "image", "raw_image", "text", "button", "toggle", "slider", "scrollbar", "input_field", "dropdown", "scroll_view", "layout_group", "empty"
        };

        private const string RectSchema = @"{ ""type"": ""object"", ""description"": ""RectTransform: {anchorPreset (<top|middle|bottom|stretch>-<left|center|right|stretch>, or 'stretch' for both), anchorMin, anchorMax, pivot, anchoredPosition, sizeDelta, width, height, offsetMin, offsetMax, insets {left,right,top,bottom}, snap (Alt+preset; default true for create_element, false for set_rect)}."" }";

        [MCPTool("manage_ugui", Tags = new[] { "ui/ugui" },
            Description = "Build uGUI and wire events. Requires com.unity.ugui. Scene edits support Undo.",
            Details = "Build uGUI (Canvas) UI like GameObject > UI does (requires com.unity.ugui). Actions: create_canvas (+ CanvasScaler, GraphicRaycaster, and an EventSystem with the right input module when missing), " +
            "create_element (the DefaultControls sub-hierarchy; TextMeshPro when its resources are imported), set_rect, layout (layout groups, ContentSizeFitter, LayoutElement), " +
            "and PERSISTENT UnityEvent listeners saved with the scene (wire_event, unwire_event, list_events). Every scene change is one Ctrl+Z step." + "\n\n" +
                "create_canvas: Canvas (renderMode overlay|camera|world; camera, planeDistance, sortingOrder) + CanvasScaler (scaleMode scale_with_screen (default) with referenceResolution [w,h] (default 1920x1080) and match 0–1, constant_pixel, constant_physical) + GraphicRaycaster, plus an EventSystem if the scene has none, with InputSystemUIInputModule when the Input System handles input, else StandaloneInputModule (an existing EventSystem with the wrong module is reported). " +
            "create_element: type panel|image|raw_image|text|button|toggle|slider|scrollbar|input_field|dropdown|scroll_view|layout_group|empty under parent (default: the scene's first root Canvas, created if missing), with the full DefaultControls sub-hierarchy (TextMeshPro versions when TMP Essential Resources are imported, else legacy Text — textMode auto|tmp|legacy); name, text (label / initial text), placeholder, options (dropdown), fontSize, textColor, textAlign, siblingIndex, rect, properties ({field: value} on the main component, or {ComponentType: {field: value}} per component — SerializedEdit names/values), layout (layout_group: horizontal|vertical|grid) + layoutGroup settings. " +
            "set_rect: rect on target (presets, anchors, pivot, position, size, insets; keeps the visual rect unless snap:true) and/or siblingIndex (child order). " +
            "layout: on target add/configure/replace/remove layoutGroup {type: horizontal|vertical|grid|none, spacing, padding (n or {left,right,top,bottom}), childAlignment (middle-center…), childControlWidth/Height, childForceExpandWidth/Height, cellSize, constraint, constraintCount…}, contentSizeFitter {horizontalFit/verticalFit: unconstrained|min|preferred} or false, layoutElement {minWidth, preferredHeight, flexibleWidth, ignoreLayout…} or false. " +
            "wire_event: PERSISTENT listener (saved with the scene, like the inspector's +) on target's UnityEvent `event` (default onClick / onValueChanged) calling `method` ('Method' or 'Component.Method', public void, property setters too) on targetObject; argument → static int/float/string/bool/Object argument, otherwise the event's own value is passed when the signature matches (dynamic), else no argument; callState runtime_only (default) | editor_and_runtime | off. unwire_event: remove by index or by targetObject+method. list_events: persistent listeners of every UnityEvent on target. " +
            "rect (create_element, set_rect): anchorPreset top-left|top-center|top-right|top-stretch|middle-left|middle-center|middle-right|middle-stretch|bottom-left|bottom-center|bottom-right|bottom-stretch|stretch-left|stretch-center|stretch-right|stretch, anchorMin, anchorMax, pivot ({x,y} 0–1), anchoredPosition {x,y}, sizeDelta {x,y}, width, height, offsetMin, offsetMax, insets {left,right,top,bottom} (distance from the anchor edges, for stretched axes); snap:true = Alt+preset (sit on the anchors / fill the parent; default for create_element), false = keep the current visual rect (default for set_rect).")]
        [MCPParam("action", Required = true, EnumValues = new[] { "create_canvas", "create_element", "set_rect", "layout", "wire_event", "unwire_event", "list_events" })]
        [MCPParam("type", EnumValues = new[] { "panel", "image", "raw_image", "text", "button", "toggle", "slider", "scrollbar", "input_field", "dropdown", "scroll_view", "layout_group", "empty" }, Description = "create_element")]
        [MCPParam("name", Description = "GameObject name")]
        [MCPParam("parent", Type = "object", JsonSchema = @"{ ""type"": [""string"", ""number"", ""object""], ""description"": ""Parent handle. Elements default to first root Canvas, created if missing."" }")]
        [MCPParam("target", Type = "object", JsonSchema = @"{ ""type"": [""string"", ""number"", ""object""], ""description"": ""RectTransform object or event owner"" }")]
        [MCPParam("renderMode", EnumValues = new[] { "overlay", "camera", "world" }, Description = "Canvas (default overlay)")]
        [MCPParam("camera", Type = "object", JsonSchema = @"{ ""type"": [""string"", ""number"", ""object""], ""description"": ""Camera handle (Camera.main)"" }")]
        [MCPParam("planeDistance", Type = "number", Description = "Canvas camera distance (100)")]
        [MCPParam("sortingOrder", Type = "number", Description = "Canvas")]
        [MCPParam("scaleMode", EnumValues = new[] { "scale_with_screen", "constant_pixel", "constant_physical" }, Description = "Canvas (scale_with_screen)")]
        [MCPParam("referenceResolution", Type = "object", JsonSchema = @"{ ""type"": [""object"", ""array""], ""description"": ""Canvas [w,h] or {x,y} (1920x1080)"" }")]
        [MCPParam("match", Type = "number", Description = "Width 0 to height 1 (.5)")]
        [MCPParam("size", Type = "object", JsonSchema = @"{ ""type"": [""object"", ""array""], ""description"": ""World Canvas {x,y} (800x600, scale .01)"" }")]
        [MCPParam("eventSystem", Type = "boolean", Description = "Ensure EventSystem (true)")]
        [MCPParam("rect", Type = "object", JsonSchema = RectSchema)]
        [MCPParam("text", Description = "Label or initial input")]
        [MCPParam("placeholder", Description = "Input field")]
        [MCPParam("options", Type = "array", ItemType = "string", Description = "Dropdown labels")]
        [MCPParam("fontSize", Type = "number", Description = "Label")]
        [MCPParam("textColor", Description = "#RRGGBB(AA) or name")]
        [MCPParam("textAlign", Description = "upper|middle|lower + '-' + left|center|right")]
        [MCPParam("siblingIndex", Type = "number", Description = "Draw/layout order, 0 first or -1 last")]
        [MCPParam("textMode", EnumValues = new[] { "auto", "tmp", "legacy" }, Description = "Auto uses TMP if essentials imported")]
        [MCPParam("properties", Type = "object", Description = "{field:value} or {ComponentType:{field:value}}")]
        [MCPParam("layout", EnumValues = new[] { "horizontal", "vertical", "grid" }, Description = "Group type (vertical)")]
        [MCPParam("layoutGroup", Type = "object", JsonSchema = @"{ ""type"": [""object"", ""string"", ""boolean""], ""description"": ""layout / create_element: {type: horizontal|vertical|grid|none, spacing, padding, childAlignment, childControlWidth, childControlHeight, childForceExpandWidth, childForceExpandHeight, cellSize, constraint, constraintCount, …}; a string is the type; false/none removes."" }")]
        [MCPParam("contentSizeFitter", Type = "object", JsonSchema = @"{ ""type"": [""object"", ""string"", ""boolean""], ""description"": ""layout: {horizontalFit, verticalFit: unconstrained|min|preferred}; 'preferred' = both; false removes."" }")]
        [MCPParam("layoutElement", Type = "object", JsonSchema = @"{ ""type"": [""object"", ""boolean""], ""description"": ""layout: {ignoreLayout, minWidth, minHeight, preferredWidth, preferredHeight, flexibleWidth, flexibleHeight, layoutPriority}; false removes."" }")]
        [MCPParam("event", Description = "UnityEvent or serialized name (button onClick, else onValueChanged)")]
        [MCPParam("component", Description = "Event owner type if ambiguous")]
        [MCPParam("targetObject", Type = "object", JsonSchema = @"{ ""type"": [""string"", ""number"", ""object""], ""description"": ""Listener handle (object, component or asset)"" }")]
        [MCPParam("method", Description = "Method, Component.Method or property setter by name")]
        [MCPParam("argument", Type = "object", JsonSchema = @"{ ""type"": [""string"", ""number"", ""boolean"", ""object"", ""null""], ""description"": ""Static value or object handle"" }")]
        [MCPParam("argumentType", EnumValues = new[] { "int", "float", "string", "bool", "object" }, Description = "Override inferred static argument type")]
        [MCPParam("dynamic", Type = "boolean", Description = "Pass event value. Default for matching signature without argument.")]
        [MCPParam("callState", EnumValues = new[] { "runtime_only", "editor_and_runtime", "off" }, Description = "Default runtime_only")]
        [MCPParam("allowDuplicate", Type = "boolean", Description = "Allow repeat target+method")]
        [MCPParam("index", Type = "number", Description = "Unwire list_events index")]
        internal static object ManageUgui(Dictionary<string, object> args)
        {
            var action = ToolRegistry.GetString(args, "action");
#if UNITY_MCP_HAS_UGUI
            try
            {
                switch (action)
                {
                    case "create_canvas":
                        using (new AuthoringUndoScope("MCP create Canvas")) return CreateCanvas(args);
                    case "create_element":
                        using (new AuthoringUndoScope("MCP create UI element")) return CreateElement(args);
                    case "set_rect":
                        using (new AuthoringUndoScope("MCP set rect")) return SetRect(args);
                    case "layout":
                        using (new AuthoringUndoScope("MCP layout")) return Layout(args);
                    case "wire_event":
                        using (new AuthoringUndoScope("MCP wire event")) return WireEvent(args);
                    case "unwire_event":
                        using (new AuthoringUndoScope("MCP unwire event")) return UnwireEvent(args);
                    case "list_events": return ListEvents(args);
                    default:
                        var s = StringSuggest.Closest(action, Actions);
                        return ToolError.InvalidArgs($"Unknown action '{action}'.", null, s != null ? $"Did you mean '{s}'?" : "See the action enum.");
                }
            }
            catch (Exception ex)
            {
                return ToolError.Make(ToolErrorCodes.ToolException, $"manage_ugui {action} threw {ex.GetType().Name}: {ex.Message}", null, false);
            }
#else
            return ToolError.NotSupported("manage_ugui needs the uGUI package (com.unity.ugui), which is not installed.", "Install it with manage_packages {action:\"add\", packageId:\"com.unity.ugui\"}, or build the UI with manage_uitk (UI Toolkit).");
#endif
        }

#if UNITY_MCP_HAS_UGUI

        // ── Shared helpers ────────────────────────────────────────────

        private static bool Has(Dictionary<string, object> args, string key) => args.TryGetValue(key, out var v) && v != null && !(v is string s && s.Length == 0);

        private static bool TryGameObject(Dictionary<string, object> args, string key, out GameObject go, out Dictionary<string, object> error)
        {
            go = null;
            error = null;
            var handle = ObjectRefResolver.ParseHandle(args[key]);
            var obj = ObjectRefResolver.Resolve(handle, out var why);
            go = obj as GameObject ?? (obj as Component)?.gameObject;
            if (go != null && !EditorUtility.IsPersistent(go)) return true;
            error = go != null
                ? ToolError.InvalidArgs($"{key} is a prefab asset; pass a scene object (edit prefabs with manage_prefab).")
                : ToolError.NotFound($"{key} '{handle}'", new[] { handle + (why != null ? $" ({why})" : "") }, "Use find_scene_objects / a previous result's hierarchyPath or globalId.");
            go = null;
            return false;
        }

        private static void SetLayerRecursively(GameObject go, int layer)
        {
            go.layer = layer;
            foreach (Transform t in go.transform) SetLayerRecursively(t.gameObject, layer);
        }

        private static Dictionary<string, object> Lite(GameObject go)
        {
            var comps = go.GetComponents<Component>().Where(c => c != null && !(c is Transform) && !(c is CanvasRenderer)).Select(c => (object)c.GetType().Name).ToList();
            return new Dictionary<string, object> { { "name", go.name }, { "hierarchyPath", ObjectRefResolver.HierarchyPath(go) }, { "components", comps } };
        }

        private static List<object> Hierarchy(GameObject root)
        {
            var list = new List<object>();
            foreach (var t in root.GetComponentsInChildren<Transform>(true))
                if (t.gameObject != root) list.Add(Lite(t.gameObject));
            return list;
        }

        // ── EventSystem ───────────────────────────────────────────────

        internal static Type InputSystemModuleType() =>
            Type.GetType("UnityEngine.InputSystem.UI.InputSystemUIInputModule, Unity.InputSystem", false);

        /// <summary>True when a new EventSystem should get InputSystemUIInputModule.</summary>
        internal static bool PreferInputSystemModule()
        {
            if (InputSystemModuleType() == null) return false;
            var handler = InputHandlingInfo.ConfiguredHandler();
            if (handler == "inputSystem" || handler == "both") return true;
            if (handler == "legacy") return false;
            return !InputHandlingInfo.LegacyInputEnabled;
        }

        internal static Dictionary<string, object> EnsureEventSystem(bool create)
        {
            var existing = ScreenGeometry.FindAll<EventSystem>(true).FirstOrDefault(e => e != null && !EditorUtility.IsPersistent(e));
            var wantIs = PreferInputSystemModule();
            if (existing != null)
            {
                var d = new Dictionary<string, object> { { "created", false }, { "object", ObjectRefResolver.Describe(existing.gameObject) } };
                var modules = existing.GetComponents<BaseInputModule>().Select(m => m.GetType().Name).ToList();
                d["inputModules"] = modules.Cast<object>().ToList();
                var handler = InputHandlingInfo.ConfiguredHandler();
                if (handler == "inputSystem" && modules.Contains("StandaloneInputModule") && !modules.Contains("InputSystemUIInputModule"))
                    d["warning"] = "Active Input Handling is the Input System but this EventSystem uses StandaloneInputModule (legacy input): UI will not receive input. Replace it with InputSystemUIInputModule (manage_gameobject add_component/remove_component).";
                else if (handler == "legacy" && modules.Contains("InputSystemUIInputModule"))
                    d["warning"] = "Active Input Handling is legacy input but this EventSystem uses InputSystemUIInputModule.";
                return d;
            }
            if (!create) return null;
            var go = new GameObject("EventSystem");
            go.AddComponent<EventSystem>();
            string moduleName;
            if (wantIs)
            {
                var module = go.AddComponent(InputSystemModuleType());
                moduleName = module.GetType().Name;
                try
                {
                    var assetProp = module.GetType().GetProperty("actionsAsset", BindingFlags.Public | BindingFlags.Instance);
                    if (assetProp != null && assetProp.GetValue(module) == null)
                        module.GetType().GetMethod("AssignDefaultActions", BindingFlags.Public | BindingFlags.Instance)?.Invoke(module, null);
                }
                catch { }
            }
            else
            {
                go.AddComponent<StandaloneInputModule>();
                moduleName = nameof(StandaloneInputModule);
            }
            Undo.RegisterCreatedObjectUndo(go, "MCP create EventSystem");
            return new Dictionary<string, object>
            {
                { "created", true },
                { "object", ObjectRefResolver.Describe(go) },
                { "inputModule", moduleName },
                { "activeInputHandling", InputHandlingInfo.ConfiguredHandler() }
            };
        }

        // ── create_canvas ─────────────────────────────────────────────

        private static object CreateCanvas(Dictionary<string, object> args)
        {
            GameObject parent = null;
            if (Has(args, "parent") && !TryGameObject(args, "parent", out parent, out var pe)) return pe;
            Camera cam = null;
            if (Has(args, "camera"))
            {
                if (!TryGameObject(args, "camera", out var camGo, out var ce)) return ce;
                cam = camGo.GetComponent<Camera>();
                if (cam == null) return ToolError.InvalidArgs($"'{camGo.name}' has no Camera.");
            }
            var mode = ToolRegistry.GetString(args, "renderMode", "overlay");
            var scaleMode = ToolRegistry.GetString(args, "scaleMode", "scale_with_screen");
            var reference = new Vector2(1920, 1080);
            if (Has(args, "referenceResolution") && !UguiRectMath.TryVector2(args["referenceResolution"], reference, out reference, out var rrError))
                return ToolError.InvalidArgs("referenceResolution: " + rrError);

            var result = CreateCanvasCore(ToolRegistry.GetString(args, "name", "Canvas"), parent, mode, cam, args, scaleMode, reference, out var canvasGo, out var error);
            if (result == null) return error;
            if (ToolRegistry.GetBool(args, "eventSystem", true)) result["eventSystem"] = EnsureEventSystem(true);
            return result;
        }

        private static Dictionary<string, object> CreateCanvasCore(string name, GameObject parent, string mode, Camera cam, Dictionary<string, object> args,
            string scaleMode, Vector2 reference, out GameObject go, out Dictionary<string, object> error)
        {
            error = null;
            go = new GameObject(name, typeof(RectTransform));
            go.layer = LayerMask.NameToLayer("UI") >= 0 ? LayerMask.NameToLayer("UI") : 5;
            if (parent != null) go.transform.SetParent(parent.transform, false);
            var canvas = go.AddComponent<Canvas>();
            var notes = new List<object>();
            switch (mode)
            {
                case "camera":
                    canvas.renderMode = RenderMode.ScreenSpaceCamera;
                    canvas.worldCamera = cam != null ? cam : Camera.main;
                    canvas.planeDistance = Has(args, "planeDistance") ? ToolRegistry.GetFloat(args, "planeDistance") : 100f;
                    if (canvas.worldCamera == null) notes.Add("No camera (no Camera.main): the canvas renders like an overlay until a camera is assigned.");
                    break;
                case "world":
                    canvas.renderMode = RenderMode.WorldSpace;
                    canvas.worldCamera = cam != null ? cam : Camera.main;
                    var size = new Vector2(800, 600);
                    if (Has(args, "size") && !UguiRectMath.TryVector2(args["size"], size, out size, out var sizeError))
                    {
                        UnityEngine.Object.DestroyImmediate(go);
                        error = ToolError.InvalidArgs("size: " + sizeError);
                        return null;
                    }
                    var rt = (RectTransform)go.transform;
                    rt.sizeDelta = size;
                    rt.localScale = Vector3.one * 0.01f;
                    break;
                default:
                    canvas.renderMode = RenderMode.ScreenSpaceOverlay;
                    break;
            }
            if (Has(args, "sortingOrder")) canvas.sortingOrder = ToolRegistry.GetInt(args, "sortingOrder");
            var scaler = go.AddComponent<CanvasScaler>();
            if (canvas.renderMode != RenderMode.WorldSpace)
            {
                switch (scaleMode)
                {
                    case "constant_pixel": scaler.uiScaleMode = CanvasScaler.ScaleMode.ConstantPixelSize; break;
                    case "constant_physical": scaler.uiScaleMode = CanvasScaler.ScaleMode.ConstantPhysicalSize; break;
                    default:
                        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
                        scaler.referenceResolution = reference;
                        scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.MatchWidthOrHeight;
                        scaler.matchWidthOrHeight = Has(args, "match") ? Mathf.Clamp01(ToolRegistry.GetFloat(args, "match")) : 0.5f;
                        break;
                }
            }
            else scaler.dynamicPixelsPerUnit = 10;
            go.AddComponent<GraphicRaycaster>();
            Undo.RegisterCreatedObjectUndo(go, "MCP create Canvas");

            var d = new Dictionary<string, object>
            {
                { "object", ObjectRefResolver.Describe(go) },
                { "renderMode", canvas.renderMode.ToString() },
                { "scaler", new Dictionary<string, object>
                    {
                        { "mode", scaler.uiScaleMode.ToString() },
                        { "referenceResolution", UguiRectMath.V(scaler.referenceResolution) },
                        { "match", Math.Round(scaler.matchWidthOrHeight, 3) }
                    }
                },
                { "sortingOrder", (long)canvas.sortingOrder }
            };
            if (canvas.worldCamera != null) d["camera"] = ObjectRefResolver.Describe(canvas.worldCamera.gameObject);
            if (notes.Count > 0) d["notes"] = notes;
            return d;
        }

        /// <summary>The first root Canvas of the loaded scenes, or null.</summary>
        private static Canvas FindRootCanvas() =>
            ScreenGeometry.FindAll<Canvas>().Where(c => c != null && c.isRootCanvas && !EditorUtility.IsPersistent(c))
                .OrderBy(c => c.renderMode == RenderMode.WorldSpace ? 1 : 0).FirstOrDefault();

        // ── create_element ────────────────────────────────────────────

        private const string kStandardSpritePath = "UI/Skin/UISprite.psd";
        private const string kBackgroundSpritePath = "UI/Skin/Background.psd";
        private const string kInputFieldBackgroundPath = "UI/Skin/InputFieldBackground.psd";
        private const string kKnobPath = "UI/Skin/Knob.psd";
        private const string kCheckmarkPath = "UI/Skin/Checkmark.psd";
        private const string kDropdownArrowPath = "UI/Skin/DropdownArrow.psd";
        private const string kMaskPath = "UI/Skin/UIMask.psd";

        private static Sprite Builtin(string path)
        {
            try { return AssetDatabase.GetBuiltinExtraResource<Sprite>(path); } catch { return null; }
        }

        private static DefaultControls.Resources StandardResources() => new DefaultControls.Resources
        {
            standard = Builtin(kStandardSpritePath),
            background = Builtin(kBackgroundSpritePath),
            inputField = Builtin(kInputFieldBackgroundPath),
            knob = Builtin(kKnobPath),
            checkmark = Builtin(kCheckmarkPath),
            dropdown = Builtin(kDropdownArrowPath),
            mask = Builtin(kMaskPath)
        };

        internal static Type TmpType(string name)
        {
            foreach (var asm in ToolRegistry.LoadedAssemblies())
            {
                if (!asm.GetName().Name.StartsWith("Unity.TextMeshPro", StringComparison.Ordinal)) continue;
                var t = asm.GetType(name, false);
                if (t != null) return t;
            }
            return null;
        }

        /// <summary>TMP is compiled in and its essential resources (TMP Settings + default font) are imported.</summary>
        internal static bool TmpReady(out string why)
        {
            why = null;
            if (TmpType("TMPro.TMP_DefaultControls") == null) { why = "TextMeshPro is not available"; return false; }
            var settings = Resources.Load("TMP Settings");
            if (settings == null) { why = "TMP Essential Resources are not imported (Window > TextMeshPro > Import TMP Essential Resources)"; return false; }
            try
            {
                var font = settings.GetType().GetProperty("defaultFontAsset", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
                if (font == null) { why = "TMP Settings has no default font asset"; return false; }
            }
            catch { }
            return true;
        }

        private static GameObject CreateTmp(string method)
        {
            var controls = TmpType("TMPro.TMP_DefaultControls");
            var resType = controls.GetNestedType("Resources", BindingFlags.Public);
            var res = Activator.CreateInstance(resType);
            void Set(string f, Sprite s) => resType.GetField(f, BindingFlags.Public | BindingFlags.Instance)?.SetValue(res, s);
            Set("standard", Builtin(kStandardSpritePath));
            Set("background", Builtin(kBackgroundSpritePath));
            Set("inputField", Builtin(kInputFieldBackgroundPath));
            Set("knob", Builtin(kKnobPath));
            Set("checkmark", Builtin(kCheckmarkPath));
            Set("dropdown", Builtin(kDropdownArrowPath));
            Set("mask", Builtin(kMaskPath));
            return (GameObject)controls.GetMethod(method, BindingFlags.Public | BindingFlags.Static, null, new[] { resType }, null).Invoke(null, new[] { res });
        }

        private static readonly Dictionary<string, string> TmpCreators = new Dictionary<string, string>
        {
            { "text", "CreateText" }, { "button", "CreateButton" }, { "input_field", "CreateInputField" }, { "dropdown", "CreateDropdown" }
        };

        private static object CreateElement(Dictionary<string, object> args)
        {
            var type = ToolRegistry.GetString(args, "type", null);
            if (string.IsNullOrEmpty(type)) return ToolError.InvalidArgs($"create_element needs type ({string.Join(", ", ElementTypes)}).");

            GameObject parent = null;
            Dictionary<string, object> createdCanvas = null;
            if (Has(args, "parent"))
            {
                if (!TryGameObject(args, "parent", out parent, out var pe)) return pe;
                if (parent.GetComponentInParent<Canvas>(true) == null)
                    return ToolError.InvalidArgs($"parent '{parent.name}' is not inside a Canvas.", null, "Create one with manage_ugui create_canvas, or pass a Canvas / UI object as parent.");
            }
            else
            {
                var canvas = FindRootCanvas();
                if (canvas == null)
                {
                    createdCanvas = CreateCanvasCore("Canvas", null, "overlay", null, new Dictionary<string, object>(), "scale_with_screen", new Vector2(1920, 1080), out var canvasGo, out var ce);
                    if (createdCanvas == null) return ce;
                    if (ToolRegistry.GetBool(args, "eventSystem", true)) createdCanvas["eventSystem"] = EnsureEventSystem(true);
                    parent = canvasGo;
                }
                else parent = canvas.gameObject;
            }

            var textMode = ToolRegistry.GetString(args, "textMode", "auto");
            var tmpOk = TmpReady(out var tmpWhy);
            var useTmp = TmpCreators.ContainsKey(type) && (textMode == "tmp" || (textMode == "auto" && tmpOk));
            if (useTmp && !tmpOk)
                return ToolError.Make(ToolErrorCodes.NotSupported, $"textMode tmp: {tmpWhy}.", "Import TMP Essential Resources (Window > TextMeshPro > Import TMP Essential Resources), or use textMode:legacy.", false);

            GameObject go;
            Type mainType;
            var res = StandardResources();
            switch (type)
            {
                case "panel": go = DefaultControls.CreatePanel(res); mainType = typeof(Image); break;
                case "image": go = DefaultControls.CreateImage(res); mainType = typeof(Image); break;
                case "raw_image": go = DefaultControls.CreateRawImage(res); mainType = typeof(RawImage); break;
                case "text": go = useTmp ? CreateTmp("CreateText") : DefaultControls.CreateText(res); mainType = null; break;
                case "button": go = useTmp ? CreateTmp("CreateButton") : DefaultControls.CreateButton(res); mainType = typeof(Button); break;
                case "toggle": go = DefaultControls.CreateToggle(res); mainType = typeof(Toggle); break;
                case "slider": go = DefaultControls.CreateSlider(res); mainType = typeof(Slider); break;
                case "scrollbar": go = DefaultControls.CreateScrollbar(res); mainType = typeof(Scrollbar); break;
                case "input_field": go = useTmp ? CreateTmp("CreateInputField") : DefaultControls.CreateInputField(res); mainType = null; break;
                case "dropdown": go = useTmp ? CreateTmp("CreateDropdown") : DefaultControls.CreateDropdown(res); mainType = null; break;
                case "scroll_view": go = DefaultControls.CreateScrollView(res); mainType = typeof(ScrollRect); break;
                case "layout_group":
                case "empty":
                    go = new GameObject(type == "empty" ? "Empty" : "LayoutGroup", typeof(RectTransform));
                    ((RectTransform)go.transform).sizeDelta = new Vector2(200, 200);
                    mainType = typeof(RectTransform);
                    break;
                default:
                    var s = StringSuggest.Closest(type, ElementTypes);
                    return ToolError.InvalidArgs($"Unknown element type '{type}'" + (s != null ? $" — did you mean '{s}'?" : "") + $". Types: {string.Join(", ", ElementTypes)}.");
            }

            var keep = false;
            try
            {
                if (Has(args, "name")) go.name = ToolRegistry.GetString(args, "name");
                go.transform.SetParent(parent.transform, false);
                SetLayerRecursively(go, parent.layer);
                var rt = (RectTransform)go.transform;
                if (Has(args, "siblingIndex")) SetSibling(go.transform, ToolRegistry.GetInt(args, "siblingIndex", -1), withUndo: false);

                // Main component.
                Component main = mainType != null ? go.GetComponent(mainType) : null;
                if (main == null)
                    main = go.GetComponents<Component>().FirstOrDefault(c => c is Selectable) ?? go.GetComponents<Component>().FirstOrDefault(c => c is Graphic) ?? (Component)go.transform;

                if (type == "layout_group")
                {
                    var kind = ToolRegistry.GetString(args, "layout", null);
                    var spec = args.TryGetValue("layoutGroup", out var lg) ? lg : null;
                    if (kind == null) kind = spec is Dictionary<string, object> lgd && lgd.TryGetValue("type", out var lt) && lt != null ? lt.ToString() : spec is string ls ? ls : "vertical";
                    if (spec != null && !(spec is Dictionary<string, object>) && !(spec is string))
                        return ToolError.InvalidArgs("layoutGroup must be an object {type, spacing, …} or a type string for create_element.");
                    // The new GameObject is registered with Undo only below (RegisterCreatedObjectUndo),
                    // so its components are added WITHOUT separate Undo records.
                    var groupResult = ApplyLayoutGroup(go, kind, spec as Dictionary<string, object>, out var lgError, withUndo: false);
                    if (groupResult == null) return ToolError.InvalidArgs("layoutGroup: " + lgError);
                    main = go.GetComponent<LayoutGroup>();
                }

                var textComponents = TextComponents(go);
                var label = LabelComponent(go, type);
                if (Has(args, "text"))
                {
                    var text = ToolRegistry.GetString(args, "text");
                    if (type == "input_field")
                    {
                        var field = go.GetComponents<Component>().FirstOrDefault(c => c is InputField || c.GetType().Name == "TMP_InputField");
                        field?.GetType().GetProperty("text")?.SetValue(field, text);
                    }
                    else if (label != null) SetText(label, text);
                    else return ToolError.InvalidArgs($"type '{type}' has no text to set.");
                }
                if (Has(args, "placeholder"))
                {
                    var ph = go.transform.Find("Text Area/Placeholder") ?? go.transform.Find("Placeholder");
                    var phText = ph != null ? ph.GetComponents<Component>().FirstOrDefault(IsText) : null;
                    if (phText == null) return ToolError.InvalidArgs("placeholder only applies to input_field.");
                    SetText(phText, ToolRegistry.GetString(args, "placeholder"));
                }
                if (Has(args, "fontSize") || Has(args, "textColor"))
                {
                    var targets = label != null ? new List<Component> { label } : textComponents;
                    Color color = default;
                    if (Has(args, "textColor") && !UitkStyles.TryColor(args["textColor"], out color, out var colorError)) return ToolError.InvalidArgs("textColor: " + colorError);
                    foreach (var tc in targets)
                    {
                        if (Has(args, "fontSize")) tc.GetType().GetProperty("fontSize")?.SetValue(tc, tc is Text ? (object)ToolRegistry.GetInt(args, "fontSize") : ToolRegistry.GetFloat(args, "fontSize"));
                        if (Has(args, "textColor")) tc.GetType().GetProperty("color")?.SetValue(tc, color);
                    }
                }
                if (Has(args, "textAlign"))
                {
                    var alignTargets = label != null ? new List<Component> { label } : textComponents;
                    if (alignTargets.Count == 0) return ToolError.InvalidArgs($"type '{type}' has no text to align.");
                    foreach (var tc in alignTargets)
                        if (!TrySetTextAlign(tc, ToolRegistry.GetString(args, "textAlign"), out var alignError)) return ToolError.InvalidArgs("textAlign: " + alignError);
                }
                if (args.TryGetValue("options", out var rawOptions) && rawOptions is List<object> options)
                {
                    var dd = go.GetComponents<Component>().FirstOrDefault(c => c is Dropdown || c.GetType().Name == "TMP_Dropdown");
                    if (dd == null) return ToolError.InvalidArgs("options only applies to dropdown.");
                    dd.GetType().GetMethod("ClearOptions")?.Invoke(dd, null);
                    dd.GetType().GetMethod("AddOptions", new[] { typeof(List<string>) })?.Invoke(dd, new object[] { options.Where(o => o != null).Select(o => o.ToString()).ToList() });
                }

                var propChanges = new List<object>();
                if (args.TryGetValue("properties", out var rawPropsAny) && rawPropsAny != null && !(rawPropsAny is Dictionary<string, object>))
                    return ToolError.InvalidArgs("properties must be an object {field: value} or {ComponentType: {field: value}}.");
                if (args.TryGetValue("rect", out var rawRectAny) && rawRectAny != null && !(rawRectAny is Dictionary<string, object>))
                    return ToolError.InvalidArgs("rect must be an object {anchorPreset, sizeDelta, anchoredPosition, …}.");
                if (args.TryGetValue("properties", out var rawProps) && rawProps is Dictionary<string, object> props && props.Count > 0)
                {
                    var err = ApplyProperties(go, main, props, propChanges, withUndo: false);
                    if (err != null) return err;
                }

                if (args.TryGetValue("rect", out var rawRect) && rawRect is Dictionary<string, object> rectSpec)
                {
                    Canvas.ForceUpdateCanvases();
                    if (!TryApplyRect(rt, rectSpec, true, out var rectError)) return ToolError.InvalidArgs("rect: " + rectError);
                }

                Undo.RegisterCreatedObjectUndo(go, "MCP create UI element");
                keep = true;

                var result = new Dictionary<string, object>
                {
                    { "object", ObjectRefResolver.Describe(go) },
                    { "type", type },
                    { "mainComponent", main.GetType().Name },
                    { "rect", UguiRectMath.Describe(rt) },
                    { "children", Hierarchy(go) }
                };
                if (textComponents.Count > 0) result["textComponent"] = textComponents[0].GetType().Name;
                if (label != null) result["label"] = ObjectRefResolver.HierarchyPath(label.gameObject);
                if (propChanges.Count > 0) result["changes"] = propChanges;
                if (createdCanvas != null) result["createdCanvas"] = createdCanvas;
                if (TmpCreators.ContainsKey(type) && !useTmp && textMode == "auto") result["note"] = $"Used legacy Text: {tmpWhy}.";
                if (main is Selectable) result["next"] = "manage_ugui wire_event {target, targetObject, method} to hook it up; ui_interact click {target} in play mode to test it.";
                return result;
            }
            finally
            {
                if (!keep && go != null) UnityEngine.Object.DestroyImmediate(go);
            }
        }

        private static bool IsText(Component c) => c is Text || (c != null && InheritsName(c.GetType(), "TMP_Text"));

        private static bool InheritsName(Type t, string name)
        {
            for (; t != null; t = t.BaseType) if (t.Name == name) return true;
            return false;
        }

        private static List<Component> TextComponents(GameObject go) =>
            go.GetComponentsInChildren<Component>(true).Where(IsText).ToList();

        /// <summary>The label text of a control (button caption, toggle label) or the text itself.</summary>
        private static Component LabelComponent(GameObject go, string type)
        {
            switch (type)
            {
                case "text": return go.GetComponents<Component>().FirstOrDefault(IsText);
                case "button":
                case "toggle":
                    return go.GetComponentsInChildren<Component>(true).FirstOrDefault(IsText);
                case "dropdown":
                    var label = go.transform.Find("Label");
                    return label != null ? label.GetComponents<Component>().FirstOrDefault(IsText) : null;
                default: return null;
            }
        }

        private static void SetText(Component c, string text) => c.GetType().GetProperty("text")?.SetValue(c, text);

        private static void SetSibling(Transform t, int index, bool withUndo)
        {
            var max = t.parent != null ? t.parent.childCount - 1 : t.GetSiblingIndex();
            var i = index < 0 ? max : Math.Min(index, max);
            if (withUndo) Undo.SetSiblingIndex(t, i, "MCP set sibling index");
            else t.SetSiblingIndex(i);
        }

        private static readonly Dictionary<string, string> TmpAlign = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "UpperLeft", "TopLeft" }, { "UpperCenter", "Top" }, { "UpperRight", "TopRight" },
            { "MiddleLeft", "Left" }, { "MiddleCenter", "Center" }, { "MiddleRight", "Right" },
            { "LowerLeft", "BottomLeft" }, { "LowerCenter", "Bottom" }, { "LowerRight", "BottomRight" }
        };

        /// <summary>Legacy Text: TextAnchor; TextMeshPro: the matching TextAlignmentOptions. Accepts "middle-center", "MiddleCenter", "center", "top-left"…</summary>
        internal static bool TrySetTextAlign(Component c, string value, out string error)
        {
            error = null;
            var raw = (value ?? "").Trim().ToLowerInvariant().Replace("top", "upper").Replace("bottom", "lower");
            var v = raw == "center" || raw == "middle" ? "MiddleCenter" : UitkStyles.KebabToPascal(raw);
            if (!Enum.TryParse<TextAnchor>(v, true, out var anchor))
            {
                error = $"'{value}' is not an alignment (upper-left … lower-right, or center).";
                return false;
            }
            var prop = c.GetType().GetProperty("alignment", BindingFlags.Public | BindingFlags.Instance);
            if (prop == null) { error = $"{c.GetType().Name} has no alignment."; return false; }
            if (prop.PropertyType == typeof(TextAnchor)) { prop.SetValue(c, anchor); return true; }
            if (prop.PropertyType.IsEnum && TmpAlign.TryGetValue(anchor.ToString(), out var tmpName))
            {
                prop.SetValue(c, Enum.Parse(prop.PropertyType, tmpName));
                return true;
            }
            error = $"cannot map '{value}' onto {prop.PropertyType.Name}.";
            return false;
        }

        /// <summary>properties: {field: v} on <paramref name="main"/>, or {ComponentType: {field: v}}. All-or-nothing per call.</summary>
        private static Dictionary<string, object> ApplyProperties(GameObject go, Component main, Dictionary<string, object> props, List<object> changes, bool withUndo)
        {
            var perComponent = props.All(kv => kv.Value is Dictionary<string, object>) &&
                props.Keys.All(k => go.GetComponents<Component>().Any(c => c != null && (c.GetType().Name == k || c.GetType().FullName == k)));
            var groups = new List<(Component comp, Dictionary<string, object> values)>();
            if (perComponent)
            {
                foreach (var kv in props)
                    groups.Add((go.GetComponents<Component>().First(c => c != null && (c.GetType().Name == kv.Key || c.GetType().FullName == kv.Key)), (Dictionary<string, object>)kv.Value));
            }
            else groups.Add((main, props));

            var sos = new List<SerializedObject>();
            foreach (var (comp, values) in groups)
            {
                var so = new SerializedObject(comp);
                var problems = new List<object>();
                if (!SerializedEdit.TryApply(so, NormalizeEnumStrings(values), changes, problems))
                    return ToolError.Make(ToolErrorCodes.InvalidArgs, $"properties on {comp.GetType().Name}: " + SerializedEdit.Summarize(problems), "Use serialized field names (get_object_data) — e.g. m_Color or color, m_Interactable, minValue.", false,
                        new Dictionary<string, object> { { "propertyProblems", problems } });
                sos.Add(so);
            }
            foreach (var so in sos)
            {
                if (withUndo) so.ApplyModifiedProperties();
                else so.ApplyModifiedPropertiesWithoutUndo();
            }
            return null;
        }

        /// <summary>"middle-center" → "MiddleCenter", "preferred" → "PreferredSize" … so enum fields accept CSS-like names.</summary>
        private static Dictionary<string, object> NormalizeEnumStrings(Dictionary<string, object> values)
        {
            var d = new Dictionary<string, object>();
            foreach (var kv in values)
            {
                var v = kv.Value;
                if (v is string s && !s.StartsWith("#", StringComparison.Ordinal) && !s.Contains("/") && !s.Contains("."))
                {
                    switch (s.ToLowerInvariant())
                    {
                        case "preferred": v = "PreferredSize"; break;
                        case "min": v = "MinSize"; break;
                        case "unconstrained": v = "Unconstrained"; break;
                        default:
                            if (s.Contains("-") || s.Contains("_")) v = UitkStyles.KebabToPascal(s);
                            break;
                    }
                }
                d[kv.Key] = v;
            }
            return d;
        }

        // ── set_rect ──────────────────────────────────────────────────

        private static readonly string[] RectKeys = { "anchorPreset", "preset", "anchorMin", "anchorMax", "pivot", "anchoredPosition", "position", "sizeDelta", "width", "height", "offsetMin", "offsetMax", "insets", "snap" };

        internal static bool TryApplyRect(RectTransform rt, Dictionary<string, object> spec, bool snapDefault, out string error)
        {
            error = null;
            var unknown = spec.Keys.Where(k => !RectKeys.Contains(k)).ToList();
            if (unknown.Count > 0)
            {
                var s = StringSuggest.Closest(unknown[0], RectKeys);
                error = $"unknown rect key '{unknown[0]}'" + (s != null ? $" (did you mean '{s}'?)" : "") + $". Keys: {string.Join(", ", RectKeys)}.";
                return false;
            }
            var parentRt = rt.parent as RectTransform;
            var parentSize = parentRt != null ? parentRt.rect.size : Vector2.zero;
            var currentSize = rt.rect.size;
            var newMin = rt.anchorMin;
            var newMax = rt.anchorMax;
            var newPivot = rt.pivot;
            var anchorsChanged = false;

            var presetName = spec.TryGetValue("anchorPreset", out var p) ? p : spec.TryGetValue("preset", out var p2) ? p2 : null;
            if (presetName != null)
            {
                if (!UguiRectMath.TryPreset(presetName.ToString(), out newMin, out newMax, out newPivot))
                {
                    var s = StringSuggest.Closest(presetName.ToString().ToLowerInvariant(), UguiRectMath.PresetNames);
                    error = $"unknown anchorPreset '{presetName}'" + (s != null ? $" (did you mean '{s}'?)" : "") + $". Presets: {string.Join(", ", UguiRectMath.PresetNames)}.";
                    return false;
                }
                anchorsChanged = true;
            }
            if (spec.TryGetValue("anchorMin", out var amin)) { if (!UguiRectMath.TryVector2(amin, newMin, out newMin, out error)) { error = "anchorMin: " + error; return false; } anchorsChanged = true; }
            if (spec.TryGetValue("anchorMax", out var amax)) { if (!UguiRectMath.TryVector2(amax, newMax, out newMax, out error)) { error = "anchorMax: " + error; return false; } anchorsChanged = true; }
            if (spec.TryGetValue("pivot", out var piv)) { if (!UguiRectMath.TryVector2(piv, newPivot, out newPivot, out error)) { error = "pivot: " + error; return false; } anchorsChanged = true; }
            var snap = spec.TryGetValue("snap", out var sn) && SerializedEdit.TryBool(sn, out var snb) ? snb : snapDefault;

            if (anchorsChanged)
            {
                if (snap)
                {
                    rt.anchorMin = newMin;
                    rt.anchorMax = newMax;
                    rt.pivot = newPivot;
                    UguiRectMath.Snap(currentSize, newMin, newMax, out var sd, out var ap);
                    rt.sizeDelta = sd;
                    rt.anchoredPosition = ap;
                }
                else
                {
                    UguiRectMath.KeepRect(parentSize, rt.anchorMin, rt.anchorMax, rt.offsetMin, rt.offsetMax, newMin, newMax, out var offMin, out var offMax);
                    rt.anchorMin = newMin;
                    rt.anchorMax = newMax;
                    rt.pivot = newPivot;
                    rt.offsetMin = offMin;
                    rt.offsetMax = offMax;
                }
            }

            if (spec.TryGetValue("sizeDelta", out var sdRaw)) { if (!UguiRectMath.TryVector2(sdRaw, rt.sizeDelta, out var v, out error)) { error = "sizeDelta: " + error; return false; } rt.sizeDelta = v; }
            if (spec.TryGetValue("width", out var w)) { if (!SerializedEdit.TryDouble(w, out var wd)) { error = "width must be a number."; return false; } rt.SetSizeWithCurrentAnchors(RectTransform.Axis.Horizontal, (float)wd); }
            if (spec.TryGetValue("height", out var h)) { if (!SerializedEdit.TryDouble(h, out var hd)) { error = "height must be a number."; return false; } rt.SetSizeWithCurrentAnchors(RectTransform.Axis.Vertical, (float)hd); }
            var posRaw = spec.TryGetValue("anchoredPosition", out var ap1) ? ap1 : spec.TryGetValue("position", out var ap2) ? ap2 : null;
            if (posRaw != null) { if (!UguiRectMath.TryVector2(posRaw, rt.anchoredPosition, out var v, out error)) { error = "anchoredPosition: " + error; return false; } rt.anchoredPosition = v; }
            if (spec.TryGetValue("offsetMin", out var omin)) { if (!UguiRectMath.TryVector2(omin, rt.offsetMin, out var v, out error)) { error = "offsetMin: " + error; return false; } rt.offsetMin = v; }
            if (spec.TryGetValue("offsetMax", out var omax)) { if (!UguiRectMath.TryVector2(omax, rt.offsetMax, out var v, out error)) { error = "offsetMax: " + error; return false; } rt.offsetMax = v; }
            if (spec.TryGetValue("insets", out var ins))
            {
                if (!(ins is Dictionary<string, object> id)) { error = "insets must be {left, right, top, bottom}."; return false; }
                var oMin = rt.offsetMin;
                var oMax = rt.offsetMax;
                if (id.TryGetValue("left", out var l) && SerializedEdit.TryDouble(l, out var ld)) oMin.x = (float)ld;
                if (id.TryGetValue("bottom", out var b) && SerializedEdit.TryDouble(b, out var bd)) oMin.y = (float)bd;
                if (id.TryGetValue("right", out var r) && SerializedEdit.TryDouble(r, out var rd)) oMax.x = -(float)rd;
                if (id.TryGetValue("top", out var t) && SerializedEdit.TryDouble(t, out var td)) oMax.y = -(float)td;
                rt.offsetMin = oMin;
                rt.offsetMax = oMax;
            }
            return true;
        }

        private static object SetRect(Dictionary<string, object> args)
        {
            if (!Has(args, "target")) return ToolError.InvalidArgs("set_rect needs target.");
            if (!TryGameObject(args, "target", out var go, out var error)) return error;
            var rt = go.transform as RectTransform;
            if (rt == null) return ToolError.InvalidArgs($"'{go.name}' has no RectTransform (not a UI object).");
            var spec = args.TryGetValue("rect", out var raw) ? raw as Dictionary<string, object> : null;
            if ((spec == null || spec.Count == 0) && !Has(args, "siblingIndex"))
                return ToolError.InvalidArgs("set_rect needs rect {anchorPreset, pivot, anchoredPosition, sizeDelta, width, height, offsetMin, offsetMax, insets, snap} and/or siblingIndex.");
            Canvas.ForceUpdateCanvases();
            var before = UguiRectMath.Describe(rt);
            var siblingBefore = rt.GetSiblingIndex();
            if (spec != null && spec.Count > 0)
            {
                Undo.RecordObject(rt, "MCP set rect");
                if (!TryApplyRect(rt, spec, false, out var rectError))
                {
                    Undo.RevertAllInCurrentGroup();
                    return ToolError.InvalidArgs("rect: " + rectError);
                }
                PrefabUtility.RecordPrefabInstancePropertyModifications(rt);
            }
            if (Has(args, "siblingIndex")) SetSibling(rt, ToolRegistry.GetInt(args, "siblingIndex", -1), withUndo: true);
            var result = new Dictionary<string, object> { { "object", ObjectRefResolver.Describe(go) }, { "before", before }, { "after", UguiRectMath.Describe(rt) } };
            if (Has(args, "siblingIndex")) result["siblingIndex"] = new Dictionary<string, object> { { "before", (long)siblingBefore }, { "after", (long)rt.GetSiblingIndex() } };
            return result;
        }

        // ── layout ────────────────────────────────────────────────────

        private static Type GroupType(string kind)
        {
            switch ((kind ?? "").ToLowerInvariant())
            {
                case "horizontal": return typeof(HorizontalLayoutGroup);
                case "vertical": return typeof(VerticalLayoutGroup);
                case "grid": return typeof(GridLayoutGroup);
                default: return null;
            }
        }

        /// <summary>
        /// Add / configure / replace / remove the LayoutGroup of <paramref name="go"/>.
        /// <paramref name="withUndo"/> false is for a GameObject created in this call and not
        /// registered with Undo yet (create_element): recording components of an object the
        /// Undo system does not know yet crashes the editor on undo, and its creation record
        /// (registered last) already covers them.
        /// </summary>
        private static Dictionary<string, object> ApplyLayoutGroup(GameObject go, string kind, Dictionary<string, object> settings, out string error, bool withUndo = true)
        {
            error = null;
            var result = new Dictionary<string, object>();
            var existing = go.GetComponent<LayoutGroup>();
            void Destroy(Component c)
            {
                if (withUndo) Undo.DestroyObjectImmediate(c);
                else UnityEngine.Object.DestroyImmediate(c);
            }
            if (kind == "none")
            {
                if (existing != null) { result["removed"] = existing.GetType().Name; Destroy(existing); }
                else result["removed"] = null;
                return result;
            }
            var type = GroupType(kind);
            if (type == null) { error = $"type must be horizontal, vertical, grid or none (got '{kind}')."; return null; }
            if (existing != null && existing.GetType() != type)
            {
                result["replaced"] = existing.GetType().Name;
                Destroy(existing);
                existing = null;
            }
            var group = existing != null ? existing : (LayoutGroup)(withUndo ? Undo.AddComponent(go, type) : go.AddComponent(type));
            result["component"] = type.Name;
            result["added"] = existing == null;
            if (settings != null)
            {
                var values = settings.Where(kv => kv.Key != "type").ToDictionary(kv => kv.Key, kv => kv.Value);
                if (values.TryGetValue("padding", out var pad) && SerializedEdit.TryDouble(pad, out var pn))
                    values["padding"] = new Dictionary<string, object> { { "left", pn }, { "right", pn }, { "top", pn }, { "bottom", pn } };
                if (values.Count > 0)
                {
                    var changes = new List<object>();
                    var err = ApplyProperties(go, group, values, changes, withUndo: withUndo);
                    if (err != null) { error = err["error"].ToString(); return null; }
                    result["changes"] = changes;
                }
            }
            return result;
        }

        private static object Layout(Dictionary<string, object> args)
        {
            if (!Has(args, "target")) return ToolError.InvalidArgs("layout needs target.");
            if (!TryGameObject(args, "target", out var go, out var error)) return error;
            if (!(go.transform is RectTransform)) return ToolError.InvalidArgs($"'{go.name}' has no RectTransform (not a UI object).");
            var result = new Dictionary<string, object> { { "object", ObjectRefResolver.Describe(go) } };
            var any = false;

            if (args.TryGetValue("layoutGroup", out var lg) && lg != null)
            {
                any = true;
                string kind;
                Dictionary<string, object> settings = null;
                if (lg is bool lb) kind = lb ? "vertical" : "none";
                else if (lg is string ls) kind = ls;
                else if (lg is Dictionary<string, object> ld)
                {
                    settings = ld;
                    kind = ld.TryGetValue("type", out var t) && t != null ? t.ToString() : (go.GetComponent<LayoutGroup>() != null ? KindOf(go.GetComponent<LayoutGroup>()) : "vertical");
                }
                else return ToolError.InvalidArgs("layoutGroup must be an object, a type string or false.");
                var r = ApplyLayoutGroup(go, kind, settings, out var lgError);
                if (r == null) { Undo.RevertAllInCurrentGroup(); return ToolError.InvalidArgs("layoutGroup: " + lgError); }
                result["layoutGroup"] = r;
            }
            if (args.TryGetValue("contentSizeFitter", out var csf) && csf != null)
            {
                any = true;
                var r = ApplySimple<ContentSizeFitter>(go, csf, v => v is string s ? new Dictionary<string, object> { { "horizontalFit", s }, { "verticalFit", s } } : null, out var e);
                if (r == null) { Undo.RevertAllInCurrentGroup(); return ToolError.InvalidArgs("contentSizeFitter: " + e); }
                result["contentSizeFitter"] = r;
            }
            if (args.TryGetValue("layoutElement", out var le) && le != null)
            {
                any = true;
                var r = ApplySimple<LayoutElement>(go, le, null, out var e);
                if (r == null) { Undo.RevertAllInCurrentGroup(); return ToolError.InvalidArgs("layoutElement: " + e); }
                result["layoutElement"] = r;
            }
            if (!any) return ToolError.InvalidArgs("layout needs layoutGroup, contentSizeFitter and/or layoutElement.");
            LayoutRebuilder.ForceRebuildLayoutImmediate((RectTransform)go.transform);
            result["rect"] = UguiRectMath.Describe((RectTransform)go.transform);
            return result;
        }

        private static string KindOf(LayoutGroup g) => g is HorizontalLayoutGroup ? "horizontal" : g is GridLayoutGroup ? "grid" : "vertical";

        private static Dictionary<string, object> ApplySimple<T>(GameObject go, object spec, Func<object, Dictionary<string, object>> shorthand, out string error) where T : Component
        {
            error = null;
            var existing = go.GetComponent<T>();
            if (spec is bool b && !b)
            {
                if (existing != null) Undo.DestroyObjectImmediate(existing);
                return new Dictionary<string, object> { { "removed", existing != null } };
            }
            var values = spec as Dictionary<string, object> ?? shorthand?.Invoke(spec);
            if (values == null && !(spec is bool)) { error = "expected an object (or false to remove)."; return null; }
            var comp = existing != null ? existing : Undo.AddComponent<T>(go);
            var result = new Dictionary<string, object> { { "component", typeof(T).Name }, { "added", existing == null } };
            if (values != null && values.Count > 0)
            {
                var changes = new List<object>();
                var err = ApplyProperties(go, comp, values, changes, withUndo: true);
                if (err != null) { error = err["error"].ToString(); return null; }
                result["changes"] = changes;
            }
            return result;
        }

        // ── Events ────────────────────────────────────────────────────

        internal sealed class EventSlot
        {
            public Component Component;
            public string PropertyPath;
            public string Name;
            public UnityEventBase Event;
            public Type[] ArgTypes;
        }

        internal static string FriendlyEventName(string propertyPath)
        {
            var n = propertyPath.StartsWith("m_", StringComparison.Ordinal) ? propertyPath.Substring(2) : propertyPath;
            return n.Length > 0 ? char.ToLowerInvariant(n[0]) + n.Substring(1) : n;
        }

        /// <summary>Top-level serialized UnityEvent fields of a component.</summary>
        internal static List<EventSlot> EventsOf(Component c)
        {
            var list = new List<EventSlot>();
            if (c == null) return list;
            using (var so = new SerializedObject(c))
            {
                var it = so.GetIterator();
                var enter = true;
                while (it.Next(enter))
                {
                    enter = false;
                    if (it.propertyType != SerializedPropertyType.Generic) continue;
                    if (it.FindPropertyRelative("m_PersistentCalls.m_Calls") == null) continue;
                    var field = FindField(c.GetType(), it.propertyPath);
                    var evt = field?.GetValue(c) as UnityEventBase;
                    if (evt == null) continue;
                    list.Add(new EventSlot { Component = c, PropertyPath = it.propertyPath, Name = FriendlyEventName(it.propertyPath), Event = evt, ArgTypes = EventArgs(evt.GetType()) });
                }
            }
            return list;
        }

        private static FieldInfo FindField(Type t, string name)
        {
            for (; t != null && t != typeof(object); t = t.BaseType)
            {
                var f = t.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                if (f != null) return f;
            }
            return null;
        }

        internal static Type[] EventArgs(Type t)
        {
            for (; t != null && t != typeof(object); t = t.BaseType)
            {
                if (!t.IsGenericType) { if (t == typeof(UnityEvent)) return Type.EmptyTypes; continue; }
                var def = t.GetGenericTypeDefinition();
                if (def == typeof(UnityEvent<>) || def == typeof(UnityEvent<,>) || def == typeof(UnityEvent<,,>) || def == typeof(UnityEvent<,,,>))
                    return t.GetGenericArguments();
            }
            return Type.EmptyTypes;
        }

        private static string DefaultEventName(GameObject go, Component only)
        {
            var comps = only != null ? new[] { only } : go.GetComponents<Component>();
            if (comps.Any(c => c is Button)) return "onClick";
            return "onValueChanged";
        }

        private static bool TryEventSlot(Dictionary<string, object> args, out EventSlot slot, out List<EventSlot> all, out Dictionary<string, object> error)
        {
            slot = null;
            all = null;
            error = null;
            if (!Has(args, "target")) { error = ToolError.InvalidArgs("target (the GameObject with the UnityEvent) is required."); return false; }
            var handle = ObjectRefResolver.ParseHandle(args["target"]);
            var obj = ObjectRefResolver.Resolve(handle, out var why);
            var go = obj as GameObject ?? (obj as Component)?.gameObject;
            if (go == null) { error = ToolError.NotFound($"target '{handle}'", new[] { handle + (why != null ? $" ({why})" : "") }); return false; }
            Component only = obj as Component;
            if (Has(args, "component"))
            {
                only = SerializedEdit.FindComponent(go, ToolRegistry.GetString(args, "component"), 0, out var ce);
                if (only == null) { error = ce; return false; }
            }
            var comps = only != null ? new[] { only } : go.GetComponents<Component>();
            all = comps.SelectMany(EventsOf).ToList();
            if (all.Count == 0)
            {
                error = ToolError.Make(ToolErrorCodes.ObjectNotFound, $"'{go.name}' has no UnityEvent fields{(only != null ? " on " + only.GetType().Name : "")}.", "Target a Button/Toggle/Slider/InputField/Dropdown or a script with a public/[SerializeField] UnityEvent.", false);
                return false;
            }
            var name = Has(args, "event") ? ToolRegistry.GetString(args, "event") : DefaultEventName(go, only);
            bool Match(EventSlot s, string n) =>
                string.Equals(s.Name, n, StringComparison.OrdinalIgnoreCase) || string.Equals(s.PropertyPath, n, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(s.Name, "on" + n, StringComparison.OrdinalIgnoreCase);
            var hits = all.Where(s => Match(s, name)).ToList();
            if (hits.Count == 0 && !Has(args, "event") && all.Count == 1) hits = all;
            if (hits.Count == 1) { slot = hits[0]; return true; }
            var names = all.Select(s => $"{s.Component.GetType().Name}.{s.Name}").ToList();
            if (hits.Count > 1)
            {
                error = ToolError.Make(ToolErrorCodes.InvalidArgs, $"event '{name}' exists on several components: {string.Join(", ", hits.Select(s => s.Component.GetType().Name))}.", "Pass component.", false,
                    new Dictionary<string, object> { { "events", names.Cast<object>().ToList() } });
                return false;
            }
            var guess = StringSuggest.Closest(name, all.Select(s => s.Name));
            error = ToolError.Make(ToolErrorCodes.InvalidArgs, $"No UnityEvent '{name}' on '{go.name}'" + (guess != null ? $" — did you mean '{guess}'?" : "."), "Events here: " + string.Join(", ", names), false,
                new Dictionary<string, object> { { "events", names.Cast<object>().ToList() } });
            return false;
        }

        private static readonly Type[] StaticArgTypes = { typeof(int), typeof(float), typeof(string), typeof(bool) };

        internal static readonly string[] ArgumentTypeNames = { "int", "float", "string", "bool", "object" };

        internal static string ArgumentTypeName(Type t) =>
            t == typeof(int) ? "int" : t == typeof(float) ? "float" : t == typeof(string) ? "string" : t == typeof(bool) ? "bool" : "object";

        /// <summary>
        /// How well a static listener parameter type fits the JSON argument (lower = better):
        /// an integer prefers int, then float, then string; a fractional number float; a
        /// boolean bool; a string string (then an Object handle, then a parseable number/bool);
        /// an object handle a UnityEngine.Object parameter. 9 = cannot take it.
        /// </summary>
        internal static int StaticArgumentRank(Type parameterType, object raw)
        {
            var kind = ArgumentTypeName(parameterType);
            switch (raw)
            {
                case bool _:
                    return kind == "bool" ? 0 : kind == "string" ? 3 : 9;
                case long _:
                case int _:
                    return kind == "int" ? 0 : kind == "float" ? 1 : kind == "string" ? 2 : kind == "object" ? 4 : kind == "bool" && SerializedEdit.TryBool(raw, out _) ? 5 : 9;
                case double _:
                case float _:
                    {
                        var d = Convert.ToDouble(raw, System.Globalization.CultureInfo.InvariantCulture);
                        var integral = Math.Abs(d - Math.Round(d)) < 1e-9;
                        return kind == "float" ? 0 : kind == "int" && integral ? 1 : kind == "string" ? 2 : 9;
                    }
                case string s:
                    if (kind == "string") return 0;
                    if (kind == "object") return 1;
                    if ((kind == "int" && SerializedEdit.TryLong(s, out _)) || (kind == "float" && SerializedEdit.TryDouble(s, out _))) return 3;
                    if (kind == "bool" && SerializedEdit.TryBool(s, out _)) return 4;
                    return 9;
                case Dictionary<string, object> _:
                    return kind == "object" ? 0 : 9;
                default:
                    return kind == "object" ? 2 : 9;
            }
        }

        private static object WireEvent(Dictionary<string, object> args)
        {
            if (!TryEventSlot(args, out var slot, out _, out var error)) return error;
            if (!Has(args, "targetObject")) return ToolError.InvalidArgs("wire_event needs targetObject (whose method is called).");
            var methodSpec = ToolRegistry.GetString(args, "method", null);
            if (string.IsNullOrWhiteSpace(methodSpec)) return ToolError.InvalidArgs("wire_event needs method ('Method' or 'Component.Method').");
            var th = ObjectRefResolver.ParseHandle(args["targetObject"]);
            var targetObj = ObjectRefResolver.Resolve(th, out var why);
            if (targetObj == null) return ToolError.NotFound($"targetObject '{th}'", new[] { th + (why != null ? $" ({why})" : "") });

            string typeFilter = null;
            var methodName = methodSpec.Trim();
            var dot = methodName.LastIndexOf('.');
            if (dot > 0) { typeFilter = methodName.Substring(0, dot); methodName = methodName.Substring(dot + 1); }

            var candidates = new List<UnityEngine.Object>();
            if (targetObj is GameObject tgo)
            {
                candidates.Add(tgo);
                candidates.AddRange(tgo.GetComponents<Component>().Where(c => c != null));
            }
            else candidates.Add(targetObj);
            if (typeFilter != null)
                candidates = candidates.Where(c => string.Equals(c.GetType().Name, typeFilter, StringComparison.OrdinalIgnoreCase) || string.Equals(c.GetType().FullName, typeFilter, StringComparison.OrdinalIgnoreCase)).ToList();
            if (candidates.Count == 0) return ToolError.NotFound($"'{typeFilter}' on '{targetObj.name}'", null, "Components: " + string.Join(", ", (targetObj is GameObject g ? g.GetComponents<Component>().Where(c => c != null).Select(c => c.GetType().Name) : new[] { targetObj.GetType().Name })));

            var hasArg = args.TryGetValue("argument", out var argRaw) && argRaw != null;
            var dynamicArg = args.TryGetValue("dynamic", out var dynRaw) && dynRaw != null && SerializedEdit.TryBool(dynRaw, out var dynB) ? (bool?)dynB : null;
            if (hasArg && dynamicArg == true) return ToolError.InvalidArgs("Pass argument (static) or dynamic:true, not both.");
            var argumentType = Has(args, "argumentType") ? ToolRegistry.GetString(args, "argumentType").Trim().ToLowerInvariant() : null;
            if (argumentType != null && !hasArg) return ToolError.InvalidArgs("argumentType needs argument (the static value).");
            if (argumentType != null && !ArgumentTypeNames.Contains(argumentType))
                return ToolError.InvalidArgs($"argumentType must be one of {string.Join(", ", ArgumentTypeNames)} (got '{argumentType}').");

            var options = new List<(UnityEngine.Object target, MethodInfo method, string mode)>();
            var seen = new List<string>();
            foreach (var c in candidates)
            {
                foreach (var m in c.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (m.Name != methodName && m.Name != "set_" + methodName) continue;
                    if (m.ReturnType != typeof(void) || m.IsGenericMethodDefinition) continue;
                    var ps = m.GetParameters();
                    seen.Add($"{c.GetType().Name}.{m.Name}({string.Join(", ", ps.Select(p => p.ParameterType.Name))})");
                    if (hasArg)
                    {
                        if (ps.Length == 1 && (StaticArgTypes.Contains(ps[0].ParameterType) || typeof(UnityEngine.Object).IsAssignableFrom(ps[0].ParameterType))
                            && (argumentType == null || ArgumentTypeName(ps[0].ParameterType) == argumentType))
                            options.Add((c, m, "static"));
                    }
                    else
                    {
                        if (dynamicArg != false && slot.ArgTypes.Length > 0 && ps.Length == slot.ArgTypes.Length && ps.Select(p => p.ParameterType).SequenceEqual(slot.ArgTypes)) options.Add((c, m, "dynamic"));
                        else if (dynamicArg != true && ps.Length == 0) options.Add((c, m, "void"));
                    }
                }
            }
            if (options.Count == 0)
            {
                var sig = slot.ArgTypes.Length == 0 ? "()" : "(" + string.Join(", ", slot.ArgTypes.Select(t => t.Name)) + ")";
                return ToolError.Make(ToolErrorCodes.InvalidArgs,
                    $"No usable public void method '{methodSpec}' on '{targetObj.name}' for {slot.Name}{sig}" + (hasArg ? " with one int/float/string/bool/Object parameter." : dynamicArg == true ? $" taking {sig}." : $" taking () or {sig}."),
                    seen.Count > 0 ? "Found: " + string.Join(", ", seen) : "Check the method name; persistent listeners need public void methods (or property setters) on a component, the GameObject, or an asset.", false,
                    new Dictionary<string, object> { { "found", seen.Cast<object>().ToList() } });
            }
            // Prefer dynamic over void when both exist (overloads). For a static argument rank the
            // overloads by the JSON value's natural type (12345 → Play(int) before Play(string),
            // "Idle" → Play(string)); argumentType forces one.
            var pick = options.FirstOrDefault(o => o.mode == "dynamic");
            var ranked = options;
            if (pick.method == null && hasArg)
            {
                ranked = options.OrderBy(o => StaticArgumentRank(o.method.GetParameters()[0].ParameterType, argRaw)).ToList();
                var best = StaticArgumentRank(ranked[0].method.GetParameters()[0].ParameterType, argRaw);
                ranked = ranked.Where(o => StaticArgumentRank(o.method.GetParameters()[0].ParameterType, argRaw) == best).ToList();
                pick = ranked[0];
            }
            if (pick.method == null) pick = options[0];
            var distinctTargets = ranked.Where(o => o.mode == pick.mode).Select(o => o.target).Distinct().ToList();
            if (distinctTargets.Count > 1)
                return ToolError.Make(ToolErrorCodes.InvalidArgs, $"'{methodName}' exists on several components of '{targetObj.name}': {string.Join(", ", distinctTargets.Select(t => t.GetType().Name))}.", "Use 'Component.Method'.", false);

            var evt = slot.Event;
            var count = evt.GetPersistentEventCount();
            for (var i = 0; i < count; i++)
            {
                if (evt.GetPersistentTarget(i) == pick.target && evt.GetPersistentMethodName(i) == pick.method.Name && !ToolRegistry.GetBool(args, "allowDuplicate"))
                    return new Dictionary<string, object>
                    {
                        { "ok", true }, { "alreadyWired", true }, { "index", (long)i },
                        { "note", "This target+method is already wired (pass allowDuplicate:true to add another)." },
                        { "listeners", DescribeListeners(slot) }
                    };
            }

            Undo.RecordObject(slot.Component, "MCP wire event");
            object argValue = null;
            try
            {
                switch (pick.mode)
                {
                    case "void":
                        UnityEventTools.AddVoidPersistentListener(evt, (UnityAction)Delegate.CreateDelegate(typeof(UnityAction), pick.target, pick.method));
                        break;
                    case "dynamic":
                    {
                        var n = slot.ArgTypes.Length;
                        var actionType = (n == 1 ? typeof(UnityAction<>) : n == 2 ? typeof(UnityAction<,>) : n == 3 ? typeof(UnityAction<,,>) : typeof(UnityAction<,,,>)).MakeGenericType(slot.ArgTypes);
                        var del = Delegate.CreateDelegate(actionType, pick.target, pick.method);
                        var add = typeof(UnityEventTools).GetMethods(BindingFlags.Public | BindingFlags.Static)
                            .First(m => m.Name == "AddPersistentListener" && m.IsGenericMethodDefinition && m.GetGenericArguments().Length == n)
                            .MakeGenericMethod(slot.ArgTypes);
                        add.Invoke(null, new object[] { evt, del });
                        break;
                    }
                    default:
                    {
                        var pt = pick.method.GetParameters()[0].ParameterType;
                        var raw = args["argument"];
                        var del = Delegate.CreateDelegate(typeof(UnityAction<>).MakeGenericType(pt), pick.target, pick.method);
                        if (pt == typeof(int))
                        {
                            if (!SerializedEdit.TryLong(raw, out var l)) return ToolError.InvalidArgs($"argument must be an integer for {pick.method.Name}(int).");
                            UnityEventTools.AddIntPersistentListener(evt, (UnityAction<int>)del, (int)l);
                            argValue = l;
                        }
                        else if (pt == typeof(float))
                        {
                            if (!SerializedEdit.TryDouble(raw, out var d)) return ToolError.InvalidArgs($"argument must be a number for {pick.method.Name}(float).");
                            UnityEventTools.AddFloatPersistentListener(evt, (UnityAction<float>)del, (float)d);
                            argValue = d;
                        }
                        else if (pt == typeof(string))
                        {
                            UnityEventTools.AddStringPersistentListener(evt, (UnityAction<string>)del, raw?.ToString() ?? "");
                            argValue = raw?.ToString() ?? "";
                        }
                        else if (pt == typeof(bool))
                        {
                            if (!SerializedEdit.TryBool(raw, out var bv)) return ToolError.InvalidArgs($"argument must be a boolean for {pick.method.Name}(bool).");
                            UnityEventTools.AddBoolPersistentListener(evt, (UnityAction<bool>)del, bv);
                            argValue = bv;
                        }
                        else
                        {
                            UnityEngine.Object argObj = null;
                            if (raw != null)
                            {
                                var ah = ObjectRefResolver.ParseHandle(raw);
                                argObj = ObjectRefResolver.Resolve(ah, out var aw);
                                if (argObj == null) return ToolError.NotFound($"argument '{ah}'", new[] { ah + (aw != null ? $" ({aw})" : "") });
                                argObj = SerializedEdit.Adapt(argObj, new List<Type> { pt });
                                if (argObj == null || !pt.IsInstanceOfType(argObj)) return ToolError.InvalidArgs($"argument is not a {pt.Name}.");
                            }
                            typeof(UnityEventTools).GetMethod("AddObjectPersistentListener", BindingFlags.Public | BindingFlags.Static).MakeGenericMethod(pt)
                                .Invoke(null, new object[] { evt, del, argObj });
                            argValue = argObj != null ? ObjectRefResolver.Describe(argObj) : null;
                        }
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                return ToolError.Make(ToolErrorCodes.ToolError, $"Could not add the listener: {ex.GetBaseException().Message}", null, false);
            }

            var index = evt.GetPersistentEventCount() - 1;
            var state = ToolRegistry.GetString(args, "callState", "runtime_only");
            evt.SetPersistentListenerState(index, state == "off" ? UnityEventCallState.Off : state == "editor_and_runtime" ? UnityEventCallState.EditorAndRuntime : UnityEventCallState.RuntimeOnly);
            EditorUtility.SetDirty(slot.Component);
            PrefabUtility.RecordPrefabInstancePropertyModifications(slot.Component);

            var result = new Dictionary<string, object>
            {
                { "ok", true },
                { "event", $"{slot.Component.GetType().Name}.{slot.Name}" },
                { "index", (long)index },
                { "mode", pick.mode },
                { "target", ObjectRefResolver.Describe(pick.target) },
                { "method", $"{pick.target.GetType().Name}.{pick.method.Name}" },
                { "callState", state },
                { "listeners", DescribeListeners(slot) }
            };
            if (argValue != null) result["argument"] = argValue;
            if (pick.mode == "dynamic") result["note"] = $"Dynamic: the event's {string.Join(", ", slot.ArgTypes.Select(t => t.Name))} value is passed.";
            if (!EditorApplication.isPlaying && state == "runtime_only") result["fires"] = "in play mode (runtime_only)";
            if (EditorApplication.isPlaying) result["warning"] = "Play mode: this change to a scene object is lost when play mode exits.";
            return result;
        }

        private static object UnwireEvent(Dictionary<string, object> args)
        {
            if (!TryEventSlot(args, out var slot, out _, out var error)) return error;
            var evt = slot.Event;
            var count = evt.GetPersistentEventCount();
            var remove = new List<int>();
            if (Has(args, "index"))
            {
                var i = ToolRegistry.GetInt(args, "index", -1);
                if (i < 0 || i >= count) return ToolError.InvalidArgs($"index {i} is out of range ({count} listener(s)).");
                remove.Add(i);
            }
            else
            {
                if (!Has(args, "method")) return ToolError.InvalidArgs("unwire_event needs index, or method (+ targetObject).");
                var methodName = ToolRegistry.GetString(args, "method");
                var dot = methodName.LastIndexOf('.');
                if (dot > 0) methodName = methodName.Substring(dot + 1);
                UnityEngine.Object targetObj = null;
                if (Has(args, "targetObject"))
                {
                    var th = ObjectRefResolver.ParseHandle(args["targetObject"]);
                    targetObj = ObjectRefResolver.Resolve(th, out _);
                    if (targetObj == null) return ToolError.NotFound($"targetObject '{th}'");
                }
                for (var i = 0; i < count; i++)
                {
                    var t = evt.GetPersistentTarget(i);
                    var m = evt.GetPersistentMethodName(i);
                    if (m != methodName && m != "set_" + methodName) continue;
                    if (targetObj != null && t != targetObj && !(targetObj is GameObject g && t is Component tc && tc.gameObject == g)) continue;
                    remove.Add(i);
                }
                if (remove.Count == 0) return ToolError.NotFound($"listener '{ToolRegistry.GetString(args, "method")}' on {slot.Name}", null, "list_events shows the wired listeners.");
            }
            Undo.RecordObject(slot.Component, "MCP unwire event");
            foreach (var i in remove.OrderByDescending(i => i)) UnityEventTools.RemovePersistentListener(evt, i);
            EditorUtility.SetDirty(slot.Component);
            PrefabUtility.RecordPrefabInstancePropertyModifications(slot.Component);
            return new Dictionary<string, object>
            {
                { "ok", true },
                { "event", $"{slot.Component.GetType().Name}.{slot.Name}" },
                { "removed", (long)remove.Count },
                { "listeners", DescribeListeners(slot) }
            };
        }

        private static object ListEvents(Dictionary<string, object> args)
        {
            if (!Has(args, "target")) return ToolError.InvalidArgs("list_events needs target.");
            var handle = ObjectRefResolver.ParseHandle(args["target"]);
            var obj = ObjectRefResolver.Resolve(handle, out var why);
            var go = obj as GameObject ?? (obj as Component)?.gameObject;
            if (go == null) return ToolError.NotFound($"target '{handle}'", new[] { handle + (why != null ? $" ({why})" : "") });
            var comps = obj is Component oc ? new Component[] { oc } : go.GetComponents<Component>();
            if (Has(args, "component"))
            {
                var c = SerializedEdit.FindComponent(go, ToolRegistry.GetString(args, "component"), 0, out var ce);
                if (c == null) return ce;
                comps = new[] { c };
            }
            var events = new List<object>();
            foreach (var slot in comps.SelectMany(EventsOf))
            {
                if (Has(args, "event") && !string.Equals(slot.Name, ToolRegistry.GetString(args, "event"), StringComparison.OrdinalIgnoreCase) && !string.Equals(slot.PropertyPath, ToolRegistry.GetString(args, "event"), StringComparison.OrdinalIgnoreCase)) continue;
                events.Add(new Dictionary<string, object>
                {
                    { "component", slot.Component.GetType().Name },
                    { "event", slot.Name },
                    { "propertyPath", slot.PropertyPath },
                    { "signature", "(" + string.Join(", ", slot.ArgTypes.Select(t => t.Name)) + ")" },
                    { "listeners", DescribeListeners(slot) }
                });
            }
            return new Dictionary<string, object> { { "object", ObjectRefResolver.Describe(go) }, { "events", events } };
        }

        private static readonly string[] ModeNames = { "dynamic", "void", "object", "int", "float", "string", "bool" };
        private static readonly string[] StateNames = { "off", "editor_and_runtime", "runtime_only" };

        internal static List<object> DescribeListeners(EventSlot slot)
        {
            var list = new List<object>();
            using (var so = new SerializedObject(slot.Component))
            {
                var calls = so.FindProperty(slot.PropertyPath + ".m_PersistentCalls.m_Calls");
                if (calls == null) return list;
                for (var i = 0; i < calls.arraySize; i++)
                {
                    var c = calls.GetArrayElementAtIndex(i);
                    var target = c.FindPropertyRelative("m_Target")?.objectReferenceValue;
                    var mode = c.FindPropertyRelative("m_Mode")?.intValue ?? 0;
                    var state = c.FindPropertyRelative("m_CallState")?.intValue ?? 2;
                    var a = c.FindPropertyRelative("m_Arguments");
                    object arg = null;
                    switch (mode)
                    {
                        case 2: var o = a?.FindPropertyRelative("m_ObjectArgument")?.objectReferenceValue; arg = o != null ? o.name : null; break;
                        case 3: arg = (long)(a?.FindPropertyRelative("m_IntArgument")?.intValue ?? 0); break;
                        case 4: arg = Math.Round(a?.FindPropertyRelative("m_FloatArgument")?.floatValue ?? 0f, 4); break;
                        case 5: arg = a?.FindPropertyRelative("m_StringArgument")?.stringValue; break;
                        case 6: arg = a?.FindPropertyRelative("m_BoolArgument")?.boolValue ?? false; break;
                    }
                    var d = new Dictionary<string, object>
                    {
                        { "index", (long)i },
                        { "target", target != null ? (object)new Dictionary<string, object> { { "type", target.GetType().Name }, { "name", target.name }, { "hierarchyPath", target is Component tc ? ObjectRefResolver.HierarchyPath(tc.gameObject) : target is GameObject tg ? ObjectRefResolver.HierarchyPath(tg) : null } } : null },
                        { "method", c.FindPropertyRelative("m_MethodName")?.stringValue },
                        { "mode", mode >= 0 && mode < ModeNames.Length ? ModeNames[mode] : mode.ToString() },
                        { "callState", state >= 0 && state < StateNames.Length ? StateNames[state] : state.ToString() }
                    };
                    if (mode >= 2) d["argument"] = arg;
                    if (target == null) d["warning"] = "Missing target: this listener does nothing.";
                    list.Add(d);
                }
            }
            return list;
        }
#endif
    }
}

#endif
