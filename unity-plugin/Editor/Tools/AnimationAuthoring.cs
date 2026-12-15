#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;

namespace UnityMCP
{
    internal static class AnimationAuthoring
    {
        internal static readonly string[] Actions = { "create_controller", "get_controller", "add_layer", "update_layer", "remove_layer", "add_event", "remove_event", "set_events", "add_state_machine", "add_parameter", "add_state", "set_default_state", "add_transition", "create_blend_tree", "create_clip", "set_curve", "remove_curve", "assign_controller" };
        internal static bool Handles(string action) => Actions.Contains(action);
        private static string S(Dictionary<string, object> a, string k, string d = "") => ToolRegistry.GetString(a, k, d);
        private static float F(Dictionary<string, object> a, string k, float d = 0)
        {
            return a.TryGetValue(k, out var raw) ? (float)GraphAuthoringApi.ConvertValue(raw, typeof(float)) : d;
        }
        private static void Require(bool ok, string why) { if (!ok) throw new ArgumentException(why); }
        private static string Named(Dictionary<string, object> a, string key)
        {
            var n = S(a, key).Trim();
            Require(n.Length > 0 && !n.Contains("/"), key + " must be a nonempty name without '/'.");
            return n;
        }
        private static string WritablePath(Dictionary<string, object> a, string extension, bool create)
        {
            var raw = S(a, "assetPath");
            if (!AuthoringAssets.TryResolveNewAssetPath(raw, extension, "assetPath", out var p, out var error)) throw new ArgumentException(error["error"].ToString());
            Require(create ? !AuthoringAssets.Exists(p) : AuthoringAssets.Exists(p), create ? "Asset already exists: " + p : "Asset not found: " + p);
            return p;
        }
        private static void Save(UnityEngine.Object obj) { EditorUtility.SetDirty(obj); AssetDatabase.SaveAssetIfDirty(obj); }
        private static object Gate(Dictionary<string, object> a, string action, string path) => MutationGate.Check(a, action, action + " on " + path, false);

        internal static object Execute(string action, Dictionary<string, object> a)
        {
            try { return Run(action, a); }
            catch (ArgumentException ex) { return ToolError.InvalidArgs(ex.Message); }
            catch (OverflowException ex) { return ToolError.InvalidArgs(ex.Message); }
            catch (FormatException ex) { return ToolError.InvalidArgs(ex.Message); }
        }
        private static object Run(string action, Dictionary<string, object> a)
        {
            var path = action == "get_controller" || action == "assign_controller" ? S(a, "assetPath") : WritablePath(a, action == "create_clip" || action == "set_curve" || action == "remove_curve" || action.EndsWith("_event") || action == "set_events" ? ".anim" : ".controller", action == "create_controller" || action == "create_clip");
            if (action == "create_controller" || action == "create_clip")
            {
                var fps = F(a, "frameRate", 60);
                Require(fps > 0 && fps <= 1000, "frameRate must be between 0 and 1000.");
                var gate = Gate(a, action, path); if (gate != null) return gate;
                if (!AuthoringAssets.EnsureParentFolders(path, out var why)) return ToolError.Make(ToolErrorCodes.ToolError, why);
                UnityEngine.Object asset;
                if (action == "create_controller") asset = AnimatorController.CreateAnimatorControllerAtPath(path);
                else
                {
                    var clip = new AnimationClip { name = System.IO.Path.GetFileNameWithoutExtension(path), frameRate = fps };
                    var settings = AnimationUtility.GetAnimationClipSettings(clip); settings.loopTime = ToolRegistry.GetBool(a, "loop");
                    AnimationUtility.SetAnimationClipSettings(clip, settings); AssetDatabase.CreateAsset(clip, path); asset = clip;
                }
                Save(asset); return new Dictionary<string, object> { { "created", path }, { "object", ObjectRefResolver.Describe(asset) } };
            }
            if (action == "set_curve" || action == "remove_curve") return SetCurve(a, path, action == "remove_curve");
            if (action == "add_event" || action == "remove_event" || action == "set_events") return Events(action, a, path);
            if (action == "assign_controller")
            {
                var runtimeController = (RuntimeAnimatorController)GraphAuthoringApi.ConvertValue(path, typeof(RuntimeAnimatorController));
                Require(runtimeController != null, "assetPath must select an AnimatorController or AnimatorOverrideController.");
                var go = ToolRegistry.FindGameObject(a); Require(go != null, "target must select a GameObject.");
                var gate = Gate(a, action, path); if (gate != null) return gate;
                var animator = go.GetComponent<Animator>();
                if (animator == null) animator = Undo.AddComponent<Animator>(go);
                Undo.RecordObject(animator, "Assign Animator controller"); animator.runtimeAnimatorController = runtimeController;
                EditorUtility.SetDirty(animator); UnityEditor.SceneManagement.EditorSceneManager.MarkSceneDirty(go.scene);
                return new Dictionary<string, object> { { "assigned", path }, { "object", ObjectRefResolver.Describe(animator) } };
            }
            var c = AssetDatabase.LoadAssetAtPath<AnimatorController>(path);
            Require(c != null, "assetPath must select an AnimatorController.");
            if (action == "get_controller") return Describe(c);
            if (action == "add_parameter")
            {
                var n = Named(a, "parameterName"); Require(!c.parameters.Any(p => p.name == n), "Parameter already exists: " + n);
                Require(Enum.TryParse(S(a, "parameterType", "Float"), true, out AnimatorControllerParameterType t) && Enum.IsDefined(typeof(AnimatorControllerParameterType), t), "Unknown parameterType.");
                var p = new AnimatorControllerParameter { name = n, type = t };
                if (t == AnimatorControllerParameterType.Bool) { Require(!a.ContainsKey("defaultValue") || a["defaultValue"] is bool, "Bool defaultValue must be boolean."); p.defaultBool = ToolRegistry.GetBool(a, "defaultValue"); }
                if (t == AnimatorControllerParameterType.Float) p.defaultFloat = F(a, "defaultValue");
                if (t == AnimatorControllerParameterType.Int) p.defaultInt = a.TryGetValue("defaultValue", out var integer) ? (int)GraphAuthoringApi.ConvertValue(integer, typeof(int)) : 0;
                var gate = Gate(a, action, path); if (gate != null) return gate;
                Undo.RecordObject(c, "Add Animator parameter"); c.AddParameter(p); Save(c); return Describe(c);
            }
            if (action == "add_layer")
            {
                var n = Named(a, "layerName"); Require(!c.layers.Any(l => l.name == n), "Layer already exists: " + n);
                var gate = Gate(a, action, path); if (gate != null) return gate;
                Undo.RecordObject(c, "Add Animator layer"); c.AddLayer(n); Save(c); return Describe(c);
            }
            var index = a.TryGetValue("layerIndex", out var layer) ? (int)GraphAuthoringApi.ConvertValue(layer, typeof(int)) : 0; Require(index >= 0 && index < c.layers.Length, "layerIndex out of range.");
            if (action == "remove_layer" || action == "update_layer")
            {
                Require(action != "remove_layer" || index > 0, "The base layer cannot be removed.");
                var layers = c.layers; var selected = layers[index];
                if (a.ContainsKey("layerName")) { var n = Named(a, "layerName"); Require(!layers.Where((l, i) => i != index).Any(l => l.name == n), "Layer name already exists."); selected.name = n; }
                if (a.ContainsKey("weight")) { var w = F(a, "weight"); Require(w >= 0 && w <= 1, "weight must be between 0 and 1."); selected.defaultWeight = w; }
                if (a.ContainsKey("blendingMode")) { Require(Enum.TryParse(S(a, "blendingMode"), true, out AnimatorLayerBlendingMode mode) && Enum.IsDefined(typeof(AnimatorLayerBlendingMode), mode), "Unknown blendingMode."); selected.blendingMode = mode; }
                if (a.ContainsKey("avatarMask")) { selected.avatarMask = (AvatarMask)GraphAuthoringApi.ConvertValue(a["avatarMask"], typeof(AvatarMask)); }
                if (a.ContainsKey("iKPass")) { Require(a["iKPass"] is bool, "iKPass must be boolean."); selected.iKPass = (bool)a["iKPass"]; }
                var gate = MutationGate.Check(a, action, action + " on layer " + index + " of " + path, action == "remove_layer"); if (gate != null) return gate;
                Undo.RecordObject(c, "Edit Animator layer");
                if (action == "remove_layer") c.RemoveLayer(index); else { layers[index] = selected; c.layers = layers; }
                Save(c); return Describe(c);
            }
            var sm = c.layers[index].stateMachine;
            foreach (var segment in S(a, "stateMachinePath").Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries))
            { sm = sm.stateMachines.Select(x => x.stateMachine).SingleOrDefault(x => x.name == segment); Require(sm != null, "State machine not found: " + segment); }
            if (action == "add_state_machine")
            {
                var n = Named(a, "stateMachineName"); Require(!sm.stateMachines.Any(x => x.stateMachine.name == n), "State machine already exists: " + n);
                var gate = Gate(a, action, path); if (gate != null) return gate;
                sm.AddStateMachine(n); Save(c); return Describe(c);
            }
            if (action == "add_state")
            {
                var n = Named(a, "stateName"); Require(!sm.states.Any(x => x.state.name == n), "State already exists: " + n);
                Motion motion = null;
                if (S(a, "motion").Length > 0) { motion = AssetDatabase.LoadAssetAtPath<Motion>(S(a, "motion")); Require(motion != null, "motion must be an AnimationClip or BlendTree asset."); }
                var gate = Gate(a, action, path); if (gate != null) return gate;
                var s = sm.AddState(n); s.motion = motion; Save(s); Save(c); return Describe(c);
            }
            if (action == "add_transition") return Transition(a, c, sm, path);
            var state = sm.states.Select(x => x.state).SingleOrDefault(x => x.name == S(a, "stateName")); Require(state != null, "stateName not found in the selected machine.");
            if (action == "set_default_state")
            {
                var gate = Gate(a, action, path); if (gate != null) return gate;
                Undo.RecordObject(sm, "Set default Animator state"); sm.defaultState = state; Save(sm); Save(c); return Describe(c);
            }
            if (action == "create_blend_tree") return Blend(a, c, state, path);
            return ToolError.InvalidArgs("Unknown animation authoring action: " + action);
        }

        private static object Transition(Dictionary<string, object> a, AnimatorController c, AnimatorStateMachine sm, string path)
        {
            var from = S(a, "fromState"); var any = from == "AnyState"; var entry = from == "Entry"; var exit = S(a, "toState") == "Exit";
            var source = sm.states.Select(x => x.state).SingleOrDefault(x => x.name == from);
            var dest = sm.states.Select(x => x.state).SingleOrDefault(x => x.name == S(a, "toState"));
            Require(any || entry || source != null, "fromState not found."); Require(exit || dest != null, "toState not found.");
            Require(!exit || !any && !entry, "Exit transitions require a state as source.");
            Require(!entry || !a.ContainsKey("duration") && !a.ContainsKey("exitTime") && !a.ContainsKey("hasExitTime"), "Entry transitions do not have duration or exit-time settings.");
            var duration = F(a, "duration", .1f); var exitTime = F(a, "exitTime", .75f); Require(duration >= 0 && exitTime >= 0, "duration and exitTime must be nonnegative.");
            var conditions = new List<AnimatorCondition>();
            Require(!a.ContainsKey("conditions") || a["conditions"] is List<object>, "conditions must be an array.");
            foreach (var raw in a.ContainsKey("conditions") ? (List<object>)a["conditions"] : new List<object>())
            {
                var item = raw as Dictionary<string, object>; Require(item != null, "Each condition must be an object.");
                var p = c.parameters.SingleOrDefault(x => x.name == S(item, "parameter")); Require(p != null, "Condition parameter not found.");
                Require(Enum.TryParse(S(item, "mode"), true, out AnimatorConditionMode mode) && Enum.IsDefined(typeof(AnimatorConditionMode), mode), "Unknown condition mode.");
                var flag = mode == AnimatorConditionMode.If || mode == AnimatorConditionMode.IfNot;
                Require(p.type == AnimatorControllerParameterType.Bool ? flag : p.type == AnimatorControllerParameterType.Trigger ? mode == AnimatorConditionMode.If : p.type == AnimatorControllerParameterType.Float ? mode == AnimatorConditionMode.Greater || mode == AnimatorConditionMode.Less : !flag, "Condition mode is incompatible with parameter type.");
                conditions.Add(new AnimatorCondition { parameter = p.name, mode = mode, threshold = F(item, "threshold") });
            }
            var gate = Gate(a, "add_transition", path); if (gate != null) return gate;
            AnimatorTransitionBase t = entry ? (AnimatorTransitionBase)sm.AddEntryTransition(dest) : any ? sm.AddAnyStateTransition(dest) : exit ? source.AddExitTransition() : source.AddTransition(dest);
            if (t is AnimatorStateTransition stateTransition) { stateTransition.hasExitTime = ToolRegistry.GetBool(a, "hasExitTime"); stateTransition.exitTime = exitTime; stateTransition.duration = duration; }
            t.conditions = conditions.ToArray();
            Save(t); Save(c); return Describe(c);
        }
        private static object Blend(Dictionary<string, object> a, AnimatorController c, AnimatorState state, string path)
        {
            Require(Enum.TryParse(S(a, "blendType", "Simple1D"), true, out BlendTreeType type) && Enum.IsDefined(typeof(BlendTreeType), type), "Unknown blendType.");
            var x = S(a, "blendParameter"); var y = S(a, "blendParameterY");
            Func<string, bool> isFloat = n => c.parameters.Any(p => p.name == n && p.type == AnimatorControllerParameterType.Float);
            Require(type == BlendTreeType.Direct || isFloat(x), "blendParameter must be an existing float parameter.");
            Require(type == BlendTreeType.Direct || type == BlendTreeType.Simple1D || isFloat(y), "blendParameterY must be an existing float parameter for 2D trees.");
            Require(a.TryGetValue("children", out var raw) && raw is List<object> list && list.Count > 0 && list.Count <= 1000, "children must contain 1–1000 motions.");
            var children = new List<ChildMotion>();
            foreach (var r in (List<object>)raw)
            {
                var d = r as Dictionary<string, object>; Require(d != null, "Each child must be an object.");
                var motion = AssetDatabase.LoadAssetAtPath<Motion>(S(d, "motion")); Require(motion != null, "Child motion not found: " + S(d, "motion"));
                var pos = Vector2.zero;
                if (d.TryGetValue("position", out var p)) { var v = p as List<object>; Require(v != null && v.Count == 2, "position must contain two numbers."); pos = new Vector2(Convert.ToSingle(v[0]), Convert.ToSingle(v[1])); Require(!float.IsNaN(pos.x) && !float.IsInfinity(pos.x) && !float.IsNaN(pos.y) && !float.IsInfinity(pos.y), "position must be finite."); }
                var direct = S(d, "directBlendParameter"); Require(type != BlendTreeType.Direct || isFloat(direct), "Each Direct child needs an existing float directBlendParameter.");
                children.Add(new ChildMotion { motion = motion, threshold = F(d, "threshold"), position = pos, timeScale = 1, directBlendParameter = direct });
            }
            var gate = Gate(a, "create_blend_tree", path); if (gate != null) return gate;
            var tree = new BlendTree { name = state.name + " Blend", blendType = type, blendParameter = x, blendParameterY = y, useAutomaticThresholds = false, children = children.ToArray() };
            AssetDatabase.AddObjectToAsset(tree, c); Undo.RegisterCreatedObjectUndo(tree, "Create blend tree"); Undo.RecordObject(state, "Assign blend tree"); state.motion = tree;
            Save(tree); Save(state); Save(c); return Describe(c);
        }
        private static object SetCurve(Dictionary<string, object> a, string path, bool remove)
        {
            var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(path); Require(clip != null, "assetPath must be an AnimationClip.");
            var type = ToolRegistry.FindType(S(a, "componentType", "Transform")); Require(type != null && typeof(Component).IsAssignableFrom(type), "componentType must resolve to a Component type.");
            var property = S(a, "propertyName"); Require(property.Length > 0, "propertyName is required.");
            var binding = EditorCurveBinding.FloatCurve(S(a, "relativePath"), type, property);
            if (remove)
            {
                Require(AnimationUtility.GetEditorCurve(clip, binding) != null, "Curve binding not found.");
                var removeGate = MutationGate.Check(a, "remove_curve", "remove " + property + " from " + path, true); if (removeGate != null) return removeGate;
                Undo.RecordObject(clip, "Remove animation curve"); AnimationUtility.SetEditorCurve(clip, binding, null); Save(clip);
                return new Dictionary<string, object> { { "updated", path }, { "removed", property } };
            }
            Require(a.TryGetValue("keys", out var raw) && raw is List<object> l && l.Count > 0 && l.Count <= 10000, "keys must contain 1–10000 keyframes.");
            var keys = new List<Keyframe>(); float prev = -1;
            foreach (var r in (List<object>)raw)
            {
                var d = r as Dictionary<string, object>; Require(d != null && d.ContainsKey("time") && d.ContainsKey("value"), "Each key requires time and value.");
                var time = F(d, "time"); Require(time >= 0 && time > prev, "Key times must be nonnegative and strictly increasing."); prev = time;
                keys.Add(new Keyframe(time, F(d, "value"), F(d, "inTangent"), F(d, "outTangent")));
            }
            var gate = Gate(a, "set_curve", path); if (gate != null) return gate;
            Undo.RecordObject(clip, "Set animation curve"); AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve(S(a, "relativePath"), type, property), new AnimationCurve(keys.ToArray())); Save(clip);
            return new Dictionary<string, object> { { "updated", path }, { "property", property }, { "keyCount", keys.Count }, { "length", clip.length } };
        }
        private static object Events(string action, Dictionary<string, object> a, string path)
        {
            var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(path); Require(clip != null, "assetPath must select an AnimationClip.");
            var events = AnimationUtility.GetAnimationEvents(clip).ToList();
            Func<Dictionary<string, object>, AnimationEvent> parse = d =>
            {
                var time = F(d, "time"); Require(time >= 0 && time <= clip.length, "Event time must be within the clip duration.");
                var function = S(d, "functionName"); Require(function.Length > 0 && function.All(ch => char.IsLetterOrDigit(ch) || ch == '_') && !char.IsDigit(function[0]), "functionName must be a method identifier.");
                return new AnimationEvent { time = time, functionName = function, floatParameter = F(d, "floatParameter"), intParameter = d.TryGetValue("intParameter", out var i) ? (int)GraphAuthoringApi.ConvertValue(i, typeof(int)) : 0,
                    stringParameter = S(d, "stringParameter"), objectReferenceParameter = d.TryGetValue("objectReferenceParameter", out var obj) ? (UnityEngine.Object)GraphAuthoringApi.ConvertValue(obj, typeof(UnityEngine.Object)) : null };
            };
            if (action == "remove_event")
            {
                Require(a.ContainsKey("eventIndex"), "eventIndex is required (from get_clip_info)."); var index = (int)GraphAuthoringApi.ConvertValue(a["eventIndex"], typeof(int));
                Require(index >= 0 && index < events.Count, "eventIndex out of range."); events.RemoveAt(index);
            }
            else if (action == "add_event") { Require(a.ContainsKey("event"), "event is required."); events.Add(parse(GraphAuthoringApi.Obj(a["event"]))); }
            else
            {
                Require(a.TryGetValue("events", out var raw) && raw is List<object> list && list.Count <= 10000, "events must be an array of at most 10000 events.");
                events = ((List<object>)raw).Select(r => parse(GraphAuthoringApi.Obj(r))).ToList();
            }
            var gate = MutationGate.Check(a, action, action + " on " + path, action == "remove_event" || action == "set_events"); if (gate != null) return gate;
            Undo.RecordObject(clip, "Edit animation events"); AnimationUtility.SetAnimationEvents(clip, events.OrderBy(e => e.time).ToArray()); Save(clip);
            return new Dictionary<string, object> { { "updated", path }, { "eventCount", events.Count } };
        }
        private static object Describe(AnimatorController c) => new Dictionary<string, object>
        {
            { "assetPath", AssetDatabase.GetAssetPath(c) },
            { "parameters", c.parameters.Select(p => (object)new Dictionary<string, object> { { "name", p.name }, { "type", p.type.ToString() } }).ToList() },
            { "layers", c.layers.Select(l => (object)new Dictionary<string, object> { { "name", l.name }, { "weight", l.defaultWeight }, { "blendingMode", l.blendingMode.ToString() }, { "avatarMask", AssetDatabase.GetAssetPath(l.avatarMask) }, { "iKPass", l.iKPass }, { "stateMachine", Machine(l.stateMachine, 0) } }).ToList() }
        };
        private static object Machine(AnimatorStateMachine sm, int depth) => new Dictionary<string, object>
        {
            { "name", sm.name }, { "defaultState", sm.defaultState?.name },
            { "states", sm.states.Select(s => (object)new Dictionary<string, object> { { "name", s.state.name }, { "motion", s.state.motion?.name }, { "motionType", s.state.motion?.GetType().Name }, { "blendTree", BlendInfo(s.state.motion as BlendTree) }, { "transitions", s.state.transitions.Select(t => TransitionInfo(t)).ToList() } }).ToList() },
            { "anyStateTransitions", sm.anyStateTransitions.Select(t => TransitionInfo(t)).ToList() },
            { "entryTransitions", sm.entryTransitions.Select(t => TransitionInfo(t)).ToList() },
            { "stateMachines", depth < 8 ? sm.stateMachines.Select(x => Machine(x.stateMachine, depth + 1)).ToList() : new List<object>() }
        };
        private static object TransitionInfo(AnimatorTransitionBase t) => new Dictionary<string, object>
        {
            { "destination", t.destinationState?.name }, { "isExit", t.isExit }, { "hasExitTime", t is AnimatorStateTransition s && s.hasExitTime }, { "duration", t is AnimatorStateTransition timed ? (object)timed.duration : null },
            { "conditions", t.conditions.Select(c => (object)new Dictionary<string, object> { { "parameter", c.parameter }, { "mode", c.mode.ToString() }, { "threshold", c.threshold } }).ToList() }
        };
        private static object BlendInfo(BlendTree tree) => tree == null ? null : new Dictionary<string, object>
        {
            { "type", tree.blendType.ToString() }, { "parameter", tree.blendParameter }, { "parameterY", tree.blendParameterY },
            { "children", tree.children.Select(c => (object)new Dictionary<string, object> { { "motion", AssetDatabase.GetAssetPath(c.motion) }, { "threshold", c.threshold }, { "position", GraphAuthoringApi.JsonValue(c.position) }, { "directBlendParameter", c.directBlendParameter } }).ToList() }
        };
    }
}
#endif
