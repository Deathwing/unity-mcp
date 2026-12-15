// AnimationTools — Animator/Animation inspection and control.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Linq;

using UnityEditor;
using UnityEditor.Animations;

using UnityEngine;

namespace UnityMCP
{
    internal static class AnimationTools
    {
        private static AnimatorController BaseController(RuntimeAnimatorController controller){while(controller is AnimatorOverrideController overrides)controller=overrides.runtimeAnimatorController;return controller as AnimatorController;}
        [MCPTool("manage_animation", Description = "Author controllers and clips. Preview edits with dryRun. Removals and event replacement require confirm:true. Asset edits persist to disk.", Details = "Inspect and author Animator controllers and animation clips. Authoring: create_controller, get_controller (recursive states/transitions/conditions), add_layer, update_layer (weight/mode/mask/IK), remove_layer, add_state_machine, add_parameter, add_state, set_default_state, add_transition (AnyState/Entry/Exit supported), create_blend_tree, create_clip, set_curve, remove_curve, add_event, remove_event, set_events, assign_controller. Removals and event replacement require confirm:true. assetPath selects the controller/clip; stateMachinePath selects nested machines. Asset edits are saved to disk and support dryRun; transactional batches cannot roll back these disk writes. Runtime play_state/crossfade/get_runtime/set_parameter; edit-mode sample_clip; configure_animator; create/set/get override controllers. assign_controller accepts base or override controllers. Imported multi-clip sample sources require clipName. Runtime control needs play mode.", Tags = new[] { "animation" })]
        [MCPParam("target", JsonSchema = ReflectionTools.TargetSchema, Description = ReflectionTools.TargetHandle)]
        [MCPParam("action", Required = true, EnumValues = new[] { "play_state", "crossfade", "sample_clip", "get_runtime", "configure_animator", "create_override_controller", "set_overrides", "get_overrides", "get_animator_info", "get_parameters", "set_parameter", "get_clips", "get_states", "get_clip_info", "create_controller", "get_controller", "add_layer", "update_layer", "remove_layer", "add_event", "remove_event", "set_events", "add_state_machine", "add_parameter", "add_state", "set_default_state", "add_transition", "create_blend_tree", "create_clip", "set_curve", "remove_curve", "assign_controller" })]
        [MCPParam("clipName", Description="Imported clip subasset")]
        [MCPParam("time", Type="number", Description="Sample seconds")]
        [MCPParam("normalizedTime", Type="number", Description="Play/fade/sample")]
        [MCPParam("path", Description="New .overrideController")]
        [MCPParam("overrides", Type="object", Description="{clipName:pathOrNull}")]
        [MCPParam("settings", Type="object", Description="configure_animator: applyRootMotion,avatar,updateMode,cullingMode,speed,fireEvents.")]
        [MCPParam("name", Description = "GameObject name or path")]
        [MCPParam("instanceId", Type = "string", Description = "GameObject ID")]
        [MCPParam("parameterName")]
        [MCPParam("parameterValue", Description = "Auto-converted")]
        [MCPParam("assetPath", Description = "Controller or clip")]
        [MCPParam("layerIndex", Type = "number", Description = "Default 0")]
        [MCPParam("stateMachinePath", Description = "Layer-relative e.g. Locomotion/Combat, empty for root")]
        [MCPParam("stateName", Description = "Create, set default or assign tree")]
        [MCPParam("stateMachineName", Description = "add_state_machine")]
        [MCPParam("layerName", Description = "add_layer")]
        [MCPParam("weight", Type = "number", Description = "Layer 0..1")]
        [MCPParam("blendingMode", EnumValues = new[] { "Override", "Additive" }, Description = "Layer")]
        [MCPParam("avatarMask", JsonSchema = "{\"type\":[\"string\",\"null\"]}", Description = "Layer mask path/guid, null clears")]
        [MCPParam("iKPass", Type = "boolean", Description = "Layer")]
        [MCPParam("event", Type = "object", Description = "add_event: {time,functionName,floatParameter?,intParameter?,stringParameter?,objectReferenceParameter?:assetPath}.")]
        [MCPParam("events", Type = "array", ItemType = "object", Description = "Replace with confirm:true. [] clears.")]
        [MCPParam("eventIndex", Type = "number", Description = "Zero-based from get_clip_info. Requires confirm:true.")]
        [MCPParam("parameterType", EnumValues = new[] { "Float", "Int", "Bool", "Trigger" }, Description = "Default Float")]
        [MCPParam("defaultValue", JsonSchema = "{\"type\":[\"number\",\"boolean\"]}", Description = "add_parameter")]
        [MCPParam("motion", Description = "Clip or BlendTree path")]
        [MCPParam("fromState", Description = "State, AnyState or Entry")]
        [MCPParam("toState", Description = "State or Exit (state sources only)")]
        [MCPParam("conditions", Type = "array", ItemType = "object", Description = "[{parameter,mode:If|IfNot|Greater|Less|Equals|NotEqual,threshold?}]")]
        [MCPParam("hasExitTime", Type = "boolean", Description = "Transition (false)")]
        [MCPParam("exitTime", Type = "number", Description = "Normalized (.75)")]
        [MCPParam("duration", Type = "number", Description = "Transition (.1)")]
        [MCPParam("blendType", EnumValues = new[] { "Simple1D", "SimpleDirectional2D", "FreeformDirectional2D", "FreeformCartesian2D", "Direct" }, Description = "Default Simple1D")]
        [MCPParam("blendParameter", Description = "Existing float")]
        [MCPParam("blendParameterY", Description = "Second float for 2D")]
        [MCPParam("children", Type = "array", ItemType = "object", Description = "[{motion:path,threshold?,position:[x,y]?,directBlendParameter?}]")]
        [MCPParam("frameRate", Type = "number", Description = "New clip (60)")]
        [MCPParam("loop", Type = "boolean", Description = "New clip (false)")]
        [MCPParam("componentType", Description = "Curve e.g. Transform")]
        [MCPParam("propertyName", Description = "Curve e.g. m_LocalPosition.x")]
        [MCPParam("relativePath", Description = "Curve, empty for root")]
        [MCPParam("keys", Type = "array", ItemType = "object", Description = "[{time,value,inTangent?,outTangent?}] increasing times >=0")]
        [MCPParam("dryRun", Type = "boolean", Description = "Preview authoring")]
        [MCPParam("confirm", Type = "boolean", Description = "Required for remove_curve, remove_layer, remove_event and set_events.")]
        [MCPParam("includeKeys", Type = "boolean", Description = "Clip keys and tangents")]
        internal static object ManageAnimation(Dictionary<string, object> args)
        {
            var action = ToolRegistry.GetString(args, "action");
            if (AnimationPlayback.Actions.Contains(action)) return AnimationPlayback.Run(args);
            if (AnimationAuthoring.Handles(action)) return AnimationAuthoring.Execute(action, args);

            switch (action)
            {
                case "get_animator_info":
                    {
                        var go = ToolRegistry.FindGameObject(args);
                        if (go == null) return ObjectRefResolver.NotFound(args);

                        var animator = go.GetComponent<Animator>();
                        if (animator == null)
                            return new Dictionary<string, object> { { "error", "No Animator component found" } };

                        var controller = BaseController(animator.runtimeAnimatorController);
                        var layers = new List<Dictionary<string, object>>();

                        if (controller != null)
                        {
                            for (int i = 0; i < controller.layers.Length; i++)
                            {
                                var layer = controller.layers[i];
                                layers.Add(new Dictionary<string, object>
                            {
                                { "index", i },
                                { "name", layer.name },
                                { "weight", layer.defaultWeight },
                                { "blendingMode", layer.blendingMode.ToString() },
                                { "stateCount", layer.stateMachine.states.Length }
                            });
                            }
                        }

                        return new Dictionary<string, object>
                    {
                        { "gameObject", go.name },
                        { "hasAnimator", true },
                        { "controllerName", controller?.name },
                        { "controllerPath", controller != null ? AssetDatabase.GetAssetPath(controller) : null },
                        { "layerCount", layers.Count },
                        { "layers", layers },
                        { "applyRootMotion", animator.applyRootMotion },
                        { "updateMode", animator.updateMode.ToString() },
                        { "cullingMode", animator.cullingMode.ToString() }
                    };
                    }

                case "get_parameters":
                    {
                        var go = ToolRegistry.FindGameObject(args);
                        if (go == null) return ObjectRefResolver.NotFound(args);

                        var animator = go.GetComponent<Animator>();
                        if (animator == null)
                            return new Dictionary<string, object> { { "error", "No Animator component found" } };

                        var controller = BaseController(animator.runtimeAnimatorController);
                        if (controller == null)
                            return new Dictionary<string, object> { { "error", "No AnimatorController assigned" } };

                        var parameters = controller.parameters.Select(p => new Dictionary<string, object>
                    {
                        { "name", p.name },
                        { "type", p.type.ToString() },
                        { "defaultFloat", p.defaultFloat },
                        { "defaultInt", p.defaultInt },
                        { "defaultBool", p.defaultBool }
                    }).ToList();

                        return new Dictionary<string, object> { { "parameters", parameters }, { "count", parameters.Count } };
                    }

                case "set_parameter":
                    {
                        var go = ToolRegistry.FindGameObject(args);
                        if (go == null) return ObjectRefResolver.NotFound(args);

                        var animator = go.GetComponent<Animator>();
                        if (animator == null)
                            return new Dictionary<string, object> { { "error", "No Animator component found" } };

                        var paramName = ToolRegistry.GetString(args, "parameterName");
                        if (string.IsNullOrEmpty(paramName))
                            return new Dictionary<string, object> { { "error", "parameterName is required" } };

                        var controller = BaseController(animator.runtimeAnimatorController);
                        if (controller == null)
                            return new Dictionary<string, object> { { "error", "No AnimatorController assigned" } };

                        var param = controller.parameters.FirstOrDefault(p => p.name == paramName);
                        if (param == null)
                            return new Dictionary<string, object> { { "error", $"Parameter '{paramName}' not found" } };

                        // Can only set runtime parameters when in Play mode
                        if (!Application.isPlaying)
                            return new Dictionary<string, object> { { "error", "Can only set parameters at runtime (Play mode)" } };

                        var valueStr = ToolRegistry.GetString(args, "parameterValue");
                        object parsed = null; try { if (param.type == AnimatorControllerParameterType.Float) parsed = GraphAuthoringApi.ConvertValue(double.Parse(valueStr, System.Globalization.CultureInfo.InvariantCulture), typeof(float)); else if (param.type == AnimatorControllerParameterType.Int) parsed = GraphAuthoringApi.ConvertValue(long.Parse(valueStr, System.Globalization.CultureInfo.InvariantCulture), typeof(int)); else if (param.type == AnimatorControllerParameterType.Bool) parsed = bool.Parse(valueStr); } catch (Exception ex) when (ex is ArgumentException || ex is FormatException || ex is OverflowException) { return ToolError.InvalidArgs(ex.Message); } var preview=MutationGate.Check(args,action,"set runtime parameter "+paramName,false);if(preview!=null)return preview;
                        switch (param.type)
                        {
                            case AnimatorControllerParameterType.Float:
                                animator.SetFloat(paramName, (float)parsed);
                                break;
                            case AnimatorControllerParameterType.Int:
                                animator.SetInteger(paramName, (int)parsed);
                                break;
                            case AnimatorControllerParameterType.Bool:
                                animator.SetBool(paramName, (bool)parsed);
                                break;
                            case AnimatorControllerParameterType.Trigger:
                                animator.SetTrigger(paramName);
                                break;
                        }

                        return new Dictionary<string, object>
                    {
                        { "set", true },
                        { "parameter", paramName },
                        { "type", param.type.ToString() }
                    };
                    }

                case "get_clips":
                    {
                        var go = ToolRegistry.FindGameObject(args);
                        if (go == null) return ObjectRefResolver.NotFound(args);

                        var animator = go.GetComponent<Animator>();
                        if (animator == null)
                            return new Dictionary<string, object> { { "error", "No Animator component found" } };

                        var clips = animator.runtimeAnimatorController?.animationClips;
                        if (clips == null)
                            return new Dictionary<string, object> { { "clips", new List<object>() }, { "count", 0 } };

                        var clipList = clips.Select(c => new Dictionary<string, object>
                    {
                        { "name", c.name },
                        { "length", c.length },
                        { "frameRate", c.frameRate },
                        { "wrapMode", c.wrapMode.ToString() },
                        { "isLooping", c.isLooping },
                        { "isHumanMotion", c.isHumanMotion },
                        { "legacy", c.legacy }
                    }).ToList();

                        return new Dictionary<string, object> { { "clips", clipList }, { "count", clipList.Count } };
                    }

                case "get_states":
                    {
                        var layerIndex = ToolRegistry.GetInt(args, "layerIndex", 0);
                        AnimatorController controller = null;

                        // Try from GameObject first
                        var go = ToolRegistry.FindGameObject(args);
                        if (go != null)
                        {
                            var animator = go.GetComponent<Animator>();
                            controller = animator?.runtimeAnimatorController as AnimatorController;
                        }

                        // Or from asset path
                        if (controller == null)
                        {
                            var assetPath = ToolRegistry.GetString(args, "assetPath");
                            if (!string.IsNullOrEmpty(assetPath))
                                controller = AssetDatabase.LoadAssetAtPath<AnimatorController>(assetPath);
                        }

                        if (controller == null)
                            return new Dictionary<string, object> { { "error", "No AnimatorController found" } };

                        if (layerIndex < 0 || layerIndex >= controller.layers.Length)
                            return new Dictionary<string, object> { { "error", $"Layer index {layerIndex} out of range (0-{controller.layers.Length - 1})" } };

                        var sm = controller.layers[layerIndex].stateMachine;
                        var states = sm.states.Select(s => new Dictionary<string, object>
                    {
                        { "name", s.state.name },
                        { "speed", s.state.speed },
                        { "motion", s.state.motion?.name },
                        { "tag", s.state.tag },
                        { "transitionCount", s.state.transitions.Length }
                    }).ToList();

                        return new Dictionary<string, object>
                    {
                        { "layer", controller.layers[layerIndex].name },
                        { "states", states },
                        { "count", states.Count },
                        { "defaultState", sm.defaultState?.name }
                    };
                    }

                case "get_clip_info":
                    {
                        var assetPath = ToolRegistry.GetString(args, "assetPath");
                        if (string.IsNullOrEmpty(assetPath))
                            return new Dictionary<string, object> { { "error", "assetPath is required" } };

                        AnimationClip clip; try { clip = AnimationImportTools.ResolveClip(assetPath, ToolRegistry.GetString(args,"clipName")); } catch (ArgumentException ex) { return ToolError.InvalidArgs(ex.Message); }
                        if (clip == null)
                            return new Dictionary<string, object> { { "error", $"AnimationClip not found at '{assetPath}'" } };

                        var bindings = AnimationUtility.GetCurveBindings(clip).Select(b =>
                        {
                            var curve = AnimationUtility.GetEditorCurve(clip, b);
                            var info = new Dictionary<string, object> { { "path", b.path }, { "property", b.propertyName }, { "type", b.type.Name }, { "keyCount", curve.length } };
                            if (ToolRegistry.GetBool(args, "includeKeys")) info["keys"] = curve.keys.Select(k => (object)new Dictionary<string, object> { { "time", k.time }, { "value", k.value }, { "inTangent", k.inTangent }, { "outTangent", k.outTangent } }).ToList();
                            return info;
                        }).ToList();

                        var events = AnimationUtility.GetAnimationEvents(clip).Select((e, i) => new Dictionary<string, object>
                    {
                        { "index", i },
                        { "functionName", e.functionName },
                        { "time", e.time },
                        { "parameter", e.stringParameter }, { "stringParameter", e.stringParameter }, { "floatParameter", e.floatParameter }, { "intParameter", e.intParameter }, { "objectReferenceParameter", AssetDatabase.GetAssetPath(e.objectReferenceParameter) }
                    }).ToList();

                        return new Dictionary<string, object>
                    {
                        { "name", clip.name },
                        { "length", clip.length },
                        { "frameRate", clip.frameRate },
                        { "frameCount", (int)(clip.length * clip.frameRate) },
                        { "wrapMode", clip.wrapMode.ToString() },
                        { "isLooping", clip.isLooping },
                        { "bindings", bindings },
                        { "events", events }
                    };
                    }

                default:
                    return new Dictionary<string, object> { { "error", $"Unknown action: {action}" } };
            }
        }
    }
}

#endif
