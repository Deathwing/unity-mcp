// RenderingTools.Volumes — the SRP Volume framework for manage_rendering:
// Volume components in the open scenes and VolumeProfile assets with their
// overrides (VolumeComponent sub-assets). Compiled only with
// UNITY_MCP_HAS_SRP_CORE (com.unity.render-pipelines.core 17+, a dependency of
// URP and HDRP); otherwise NOT_SUPPORTED.
//
// Overrides mirror VolumeComponentListEditor.AddComponent / RemoveComponent:
// the component is created hidden (HideInInspector | HideInHierarchy), stored
// as a sub-asset of the profile, appended to the profile's `components` list
// through a SerializedObject, and Undo-registered; removal unlinks first and
// destroys after ApplyModifiedProperties. Parameter writes go through
// SerializedEdit on "<field>.m_Value" with "<field>.m_OverrideState" set to
// true, so colors, enums, textures and vectors coerce like every other tool;
// ClampedFloat/MinFloat/… parameters are clamped to their min/max first.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;

using UnityEditor;

using UnityEngine;
using UnityEngine.Rendering;

namespace UnityMCP
{
    internal static partial class RenderingTools
    {
        internal static readonly string[] OverrideSuffixes = { "Override", "Volume", "Component" };

#if UNITY_MCP_HAS_SRP_CORE

        // ── Override type resolution ──────────────────────────────────

        private static Type ActivePipelineAssetType()
        {
            var rp = GraphicsSettings.currentRenderPipeline;
            return rp != null ? rp.GetType() : null;
        }

        internal static bool OverrideSupportedOnActivePipeline(Type t)
        {
            var assetType = ActivePipelineAssetType();
            if (assetType == null) return true;
            try { return SupportedOnRenderPipelineAttribute.IsTypeSupportedOnRenderPipeline(t, assetType); }
            catch { return true; }
        }

        private static List<(Type type, string[] names)> OverrideTypeCandidates()
        {
            var list = new List<(Type, string[])>();
            foreach (var t in TypeCache.GetTypesDerivedFrom<VolumeComponent>())
            {
                if (t.IsAbstract || t.ContainsGenericParameters || t.GetCustomAttribute<ObsoleteAttribute>() != null) continue;
                var names = new List<string> { t.Name, t.FullName };
                var menu = t.GetCustomAttribute<VolumeComponentMenu>();
                if (menu != null && !string.IsNullOrEmpty(menu.menu))
                {
                    names.Add(menu.menu);
                    var slash = menu.menu.LastIndexOf('/');
                    if (slash >= 0 && slash < menu.menu.Length - 1) names.Add(menu.menu.Substring(slash + 1));
                }
                list.Add((t, names.ToArray()));
            }
            return list;
        }

        private static int OverridePreference(Type t)
        {
            var score = 0;
            if (OverrideSupportedOnActivePipeline(t)) score += 2;
            if (t.Namespace == "UnityEngine.Rendering.Universal") score += 1;
            return score;
        }

        private static Type ResolveOverrideType(string name, out Dictionary<string, object> error) =>
            ResolveNamedType(name, OverrideTypeCandidates(), "VolumeComponent (override)", OverrideSuffixes, OverridePreference, out error);

        private static object ListOverrideTypes(Dictionary<string, object> args)
        {
            var items = new List<object>();
            foreach (var (t, names) in OverrideTypeCandidates().OrderBy(c => c.type.FullName))
            {
                var menu = t.GetCustomAttribute<VolumeComponentMenu>();
                items.Add(new Dictionary<string, object>
                {
                    { "type", t.Name },
                    { "fullType", t.FullName },
                    { "menu", menu?.menu },
                    { "supportedOnActivePipeline", OverrideSupportedOnActivePipeline(t) }
                });
            }
            var rp = GraphicsSettings.currentRenderPipeline;
            return new Dictionary<string, object>
            {
                { "pipeline", PipelineKind(rp != null ? rp.GetType() : null) },
                { "count", items.Count },
                { "types", items }
            };
        }

        // ── Parameters (reflection over the component's VolumeParameter fields) ──

        internal static List<FieldInfo> ParameterFields(Type componentType)
        {
            var fields = new List<FieldInfo>();
            for (var t = componentType; t != null && t != typeof(VolumeComponent) && t != typeof(ScriptableObject); t = t.BaseType)
            {
                foreach (var f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    if (typeof(VolumeParameter).IsAssignableFrom(f.FieldType)) fields.Add(f);
            }
            return fields.OrderBy(f => f.MetadataToken).ToList();
        }

        private static object MemberValue(object o, string name)
        {
            if (o == null) return null;
            var t = o.GetType();
            var f = t.GetField(name, BindingFlags.Instance | BindingFlags.Public);
            if (f != null) return f.GetValue(o);
            var p = t.GetProperty(name, BindingFlags.Instance | BindingFlags.Public);
            return p != null && p.GetIndexParameters().Length == 0 ? p.GetValue(o) : null;
        }

        private static bool TryNumber(object o, out double d)
        {
            d = 0;
            switch (o)
            {
                case float f: d = f; return true;
                case int i: d = i; return true;
                case double x: d = x; return true;
                default: return false;
            }
        }

        private static Dictionary<string, object> DescribeParameter(SerializedObject so, FieldInfo field, VolumeComponent component)
        {
            var d = new Dictionary<string, object>
            {
                { "name", field.Name },
                { "parameterType", field.FieldType.Name }
            };
            var prop = so.FindProperty(field.Name);
            var value = prop?.FindPropertyRelative("m_Value");
            var state = prop?.FindPropertyRelative("m_OverrideState");
            if (state != null) d["overrideState"] = state.boolValue;
            if (value != null)
            {
                d["value"] = SerializedEdit.Snapshot(value);
                d["valueType"] = value.propertyType == SerializedPropertyType.Generic ? value.type : value.propertyType.ToString();
                if (value.propertyType == SerializedPropertyType.Enum) d["enumNames"] = value.enumNames.Cast<object>().ToList();
            }
            else d["note"] = "value is not serialized (read-only here)";
            var param = field.GetValue(component);
            if (TryNumber(MemberValue(param, "min"), out var min)) d["min"] = Math.Round(min, 6);
            if (TryNumber(MemberValue(param, "max"), out var max)) d["max"] = Math.Round(max, 6);
            return d;
        }

        private static Dictionary<string, object> DescribeOverride(VolumeComponent c, int index)
        {
            if (c == null) return new Dictionary<string, object> { { "index", index }, { "missing", true } };
            var so = new SerializedObject(c);
            var parameters = ParameterFields(c.GetType()).Select(f => (object)DescribeParameter(so, f, c)).ToList();
            var d = new Dictionary<string, object>
            {
                { "index", index },
                { "type", c.GetType().Name },
                { "fullType", c.GetType().FullName },
                { "active", c.active },
                { "overriddenCount", parameters.OfType<Dictionary<string, object>>().Count(p => p.TryGetValue("overrideState", out var s) && s is bool b && b) },
                { "parameters", parameters }
            };
            if (!OverrideSupportedOnActivePipeline(c.GetType())) d["warning"] = "not supported on the active render pipeline (ignored when rendering)";
            return d;
        }

        private static Dictionary<string, object> DescribeProfile(VolumeProfile profile, bool full)
        {
            var d = new Dictionary<string, object> { { "profile", ObjectRefResolver.Describe(profile) } };
            var list = new List<object>();
            for (var i = 0; i < profile.components.Count; i++)
            {
                var c = profile.components[i];
                if (full) list.Add(DescribeOverride(c, i));
                else list.Add(c == null ? "<missing>" : (object)(c.GetType().Name + (c.active ? "" : " (inactive)")));
            }
            d["overrides"] = list;
            d["count"] = list.Count;
            return d;
        }

        /// <summary>
        /// Assign {parameter: value | {value, overrideState}} on a VolumeComponent's
        /// SerializedObject. Clamps numeric values to the parameter's min/max.
        /// Does NOT apply.
        /// </summary>
        private static bool TryApplyParameters(SerializedObject so, VolumeComponent component, Dictionary<string, object> parameters, List<object> changes, List<object> problems)
        {
            if (parameters == null) return true;
            var fields = ParameterFields(component.GetType());
            foreach (var kv in parameters)
            {
                var hits = MatchNames(kv.Key, fields.Select(f => new[] { f.Name, "m_" + f.Name }).ToList());
                if (hits.Count != 1)
                {
                    var guess = StringSuggest.Closest(kv.Key, fields.Select(f => f.Name));
                    var problem = new Dictionary<string, object>
                    {
                        { "property", kv.Key },
                        { "error", $"{component.GetType().Name} has no parameter '{kv.Key}'" + (guess != null ? $" — did you mean '{guess}'?" : ".") },
                        { "parameters", fields.Select(f => (object)f.Name).ToList() }
                    };
                    if (guess != null) problem["didYouMean"] = guess;
                    problems.Add(problem);
                    continue;
                }
                var field = fields[hits[0]];
                var prop = so.FindProperty(field.Name);
                var valueProp = prop?.FindPropertyRelative("m_Value");
                var stateProp = prop?.FindPropertyRelative("m_OverrideState");
                if (valueProp == null || stateProp == null)
                {
                    problems.Add(new Dictionary<string, object> { { "property", kv.Key }, { "error", $"parameter '{field.Name}' ({field.FieldType.Name}) has no serialized value." } });
                    continue;
                }

                var raw = kv.Value;
                var overrideState = true;
                var hasValue = true;
                if (raw is Dictionary<string, object> wrapper && wrapper.Count > 0 &&
                    wrapper.Keys.All(k => k == "value" || k == "overrideState" || k == "override"))
                {
                    hasValue = wrapper.TryGetValue("value", out raw);
                    if (wrapper.TryGetValue("overrideState", out var os) || wrapper.TryGetValue("override", out os))
                    {
                        if (!SerializedEdit.TryBool(os, out overrideState))
                        {
                            problems.Add(new Dictionary<string, object> { { "property", kv.Key }, { "error", "overrideState must be a boolean." } });
                            continue;
                        }
                    }
                }

                var before = new Dictionary<string, object> { { "value", SerializedEdit.Snapshot(valueProp) }, { "overrideState", stateProp.boolValue } };
                var clamped = false;
                if (hasValue && (valueProp.propertyType == SerializedPropertyType.Float || valueProp.propertyType == SerializedPropertyType.Integer) && SerializedEdit.TryDouble(raw, out var number))
                {
                    var param = field.GetValue(component);
                    var c = number;
                    if (TryNumber(MemberValue(param, "min"), out var min) && c < min) c = min;
                    if (TryNumber(MemberValue(param, "max"), out var max) && c > max) c = max;
                    if (c != number) { clamped = true; raw = c; }
                }
                if (hasValue && !SerializedEdit.TryAssign(valueProp, raw, out var assignError))
                {
                    problems.Add(new Dictionary<string, object>
                    {
                        { "property", kv.Key }, { "propertyPath", valueProp.propertyPath },
                        { "valueType", valueProp.propertyType == SerializedPropertyType.Generic ? valueProp.type : valueProp.propertyType.ToString() },
                        { "error", assignError }
                    });
                    continue;
                }
                stateProp.boolValue = overrideState;
                var change = new Dictionary<string, object>
                {
                    { "parameter", field.Name },
                    { "propertyPath", valueProp.propertyPath },
                    { "before", before },
                    { "after", new Dictionary<string, object> { { "value", SerializedEdit.Snapshot(valueProp) }, { "overrideState", stateProp.boolValue } } }
                };
                if (clamped) change["clamped"] = true;
                changes.Add(change);
            }
            return problems.Count == 0;
        }

        // ── Profile / volume resolution ───────────────────────────────

        private static VolumeProfile ResolveProfile(Dictionary<string, object> args, out Volume volume, out Dictionary<string, object> error)
        {
            volume = null;
            error = null;
            if (args.TryGetValue("profile", out var rawProfile) && rawProfile != null && rawProfile.ToString().Length > 0)
            {
                var o = ResolveHandle(rawProfile, out var why);
                if (o is VolumeProfile vp) return vp;
                if (o is Volume v0 && v0.sharedProfile != null) { volume = v0; return v0.sharedProfile; }
                if (o is GameObject g0 && g0.TryGetComponent<Volume>(out var gv) && gv.sharedProfile != null) { volume = gv; return gv.sharedProfile; }
                error = o == null
                    ? ToolError.NotFound($"VolumeProfile {rawProfile}", new[] { why }, "Pass a VolumeProfile asset path/guid (list_volumes shows the profiles in use), or create one with create_profile.")
                    : ToolError.InvalidArgs($"'{o.name}' is a {o.GetType().Name}, not a VolumeProfile.");
                return null;
            }
            if (args.TryGetValue("target", out var rawTarget) && rawTarget != null && rawTarget.ToString().Length > 0)
            {
                var o = ResolveHandle(rawTarget, out var why);
                var v = o as Volume ?? (o as GameObject)?.GetComponent<Volume>() ?? (o as Component)?.GetComponent<Volume>();
                if (v == null)
                {
                    error = o == null
                        ? ToolError.NotFound($"Volume {rawTarget}", new[] { why }, "list_volumes shows the Volumes in the open scenes.")
                        : ToolError.InvalidArgs($"'{o.name}' has no Volume component.", null, "create_volume {target:'" + o.name + "'} adds one.");
                    return null;
                }
                volume = v;
                if (v.sharedProfile == null)
                {
                    error = ToolError.InvalidArgs($"Volume '{v.name}' has no profile.", null, "Assign one with manage_gameobject set_properties (sharedProfile), or recreate with create_volume {target, profilePath}.");
                    return null;
                }
                return v.sharedProfile;
            }
            error = ToolError.InvalidArgs("Pass 'profile' (VolumeProfile asset) or 'target' (a Volume).", null, "list_volumes lists the Volumes and their profiles.");
            return null;
        }

        private static VolumeComponent FindOverride(VolumeProfile profile, Type type) =>
            profile.components.FirstOrDefault(c => c != null && c.GetType() == type);

        private static void SaveProfile(VolumeProfile profile)
        {
            EditorUtility.SetDirty(profile);
            if (EditorUtility.IsPersistent(profile)) AssetDatabase.SaveAssetIfDirty(profile);
        }

        /// <summary>
        /// Create one override sub-asset (Undo-registered) with parameters applied.
        /// Validates first; returns null + problems when a parameter fails.
        /// </summary>
        private static VolumeComponent AddOverrideCore(VolumeProfile profile, Type type, Dictionary<string, object> parameters, bool? active,
            List<object> changes, List<object> problems, bool commit)
        {
            var component = (VolumeComponent)ScriptableObject.CreateInstance(type);
            component.hideFlags = HideFlags.HideInInspector | HideFlags.HideInHierarchy;
            component.name = type.Name;
            var so = new SerializedObject(component);
            if (!TryApplyParameters(so, component, parameters, changes, problems) || !commit)
            {
                UnityEngine.Object.DestroyImmediate(component);
                return null;
            }
            so.ApplyModifiedPropertiesWithoutUndo();
            if (active.HasValue) component.active = active.Value;

            var profileSo = new SerializedObject(profile);
            profileSo.Update();
            Undo.RegisterCreatedObjectUndo(component, "Add Volume Override");
            if (EditorUtility.IsPersistent(profile)) AssetDatabase.AddObjectToAsset(component, profile);
            var list = profileSo.FindProperty("components");
            list.arraySize++;
            list.GetArrayElementAtIndex(list.arraySize - 1).objectReferenceValue = component;
            profileSo.ApplyModifiedProperties();
            return component;
        }

        /// <summary>Validate {Type: {param: value}} entries; resolved types in order.</summary>
        private static bool TryResolveOverrides(Dictionary<string, object> overrides, out List<(Type type, Dictionary<string, object> parameters)> resolved, out Dictionary<string, object> error)
        {
            resolved = new List<(Type, Dictionary<string, object>)>();
            error = null;
            if (overrides == null) return true;
            foreach (var kv in overrides)
            {
                var type = ResolveOverrideType(kv.Key, out error);
                if (type == null) return false;
                if (resolved.Any(r => r.type == type))
                {
                    error = ToolError.InvalidArgs($"override type {type.Name} is listed twice.");
                    return false;
                }
                var p = kv.Value as Dictionary<string, object>;
                if (kv.Value != null && p == null)
                {
                    error = ToolError.InvalidArgs($"overrides.{kv.Key} must be an object of parameters, e.g. {{\"intensity\": 1}}.");
                    return false;
                }
                // dry validation on a throwaway instance
                var probe = (VolumeComponent)ScriptableObject.CreateInstance(type);
                try
                {
                    var problems = new List<object>();
                    if (!TryApplyParameters(new SerializedObject(probe), probe, p, new List<object>(), problems))
                    {
                        error = PropertyError($"overrides.{kv.Key}", problems, $"get_profile shows {type.Name}'s parameters after adding it; names are the C# field names (e.g. intensity, threshold, tint).");
                        return false;
                    }
                }
                finally { UnityEngine.Object.DestroyImmediate(probe); }
                resolved.Add((type, p));
            }
            return true;
        }

        private static List<object> AddResolvedOverrides(VolumeProfile profile, List<(Type type, Dictionary<string, object> parameters)> resolved)
        {
            var added = new List<object>();
            foreach (var (type, parameters) in resolved)
            {
                var changes = new List<object>();
                var existing = FindOverride(profile, type);
                if (existing != null)
                {
                    var so = new SerializedObject(existing);
                    TryApplyParameters(so, existing, parameters, changes, new List<object>());
                    so.ApplyModifiedProperties();
                    added.Add(new Dictionary<string, object> { { "type", type.Name }, { "existing", true }, { "changes", changes } });
                    continue;
                }
                AddOverrideCore(profile, type, parameters, null, changes, new List<object>(), true);
                added.Add(new Dictionary<string, object> { { "type", type.Name }, { "changes", changes } });
            }
            return added;
        }

        private static VolumeProfile CreateProfileAsset(string path)
        {
            var profile = ScriptableObject.CreateInstance<VolumeProfile>();
            profile.name = Path.GetFileNameWithoutExtension(path);
            AssetDatabase.CreateAsset(profile, path);
            return profile;
        }

        // ── list_volumes ──────────────────────────────────────────────

        private static Dictionary<string, object> DescribeVolume(Volume v)
        {
            var d = new Dictionary<string, object>
            {
                { "object", ObjectRefResolver.Describe(v.gameObject) },
                { "enabled", v.enabled && v.gameObject.activeInHierarchy },
                { "mode", v.isGlobal ? "global" : "local" },
                { "priority", v.priority },
                { "weight", v.weight },
                { "blendDistance", v.blendDistance },
                { "layer", LayerMask.LayerToName(v.gameObject.layer) }
            };
            if (!v.isGlobal)
            {
                var colliders = v.GetComponents<Collider>();
                d["colliders"] = colliders.Select(c => (object)c.GetType().Name).ToList();
                if (colliders.Length == 0) d["warning"] = "local Volume without a Collider has no effect";
            }
            if (v.sharedProfile != null)
            {
                var p = DescribeProfile(v.sharedProfile, false);
                d["profile"] = p["profile"];
                d["overrides"] = p["overrides"];
            }
            else d["profile"] = null;
            return d;
        }

        private static object ListVolumes(Dictionary<string, object> args)
        {
            var volumes = ScreenGeometry.FindAll<Volume>(true)
                .Where(v => v != null && !EditorUtility.IsPersistent(v))
                .OrderByDescending(v => v.priority).ThenBy(v => ObjectRefResolver.HierarchyPath(v.gameObject), StringComparer.Ordinal)
                .Select(v => (object)DescribeVolume(v)).ToList();
            var rp = GraphicsSettings.currentRenderPipeline;
            var result = new Dictionary<string, object>
            {
                { "pipeline", PipelineKind(rp != null ? rp.GetType() : null) },
                { "count", volumes.Count },
                { "volumes", volumes }
            };
            if (rp == null && volumes.Count > 0) result["warning"] = "The Built-in pipeline is active: Volumes have no effect until a URP/HDRP asset is assigned.";
            return result;
        }

        // ── create_profile / create_volume ────────────────────────────

        private static object CreateProfile(Dictionary<string, object> args)
        {
            if (!TryNewAssetPath(args, ToolRegistry.GetString(args, "profilePath"), "profilePath", out var path, out var exists, out var error)) return error;
            if (!TryResolveOverrides(args.TryGetValue("overrides", out var o) ? o as Dictionary<string, object> : null, out var resolved, out error)) return error;
            var gate = MutationGate.Check(args, "create_profile", $"create VolumeProfile '{path}'" + (exists ? " REPLACING the existing asset" : "") + (resolved.Count > 0 ? $" with {resolved.Count} override(s)" : ""),
                exists, () => new Dictionary<string, object> { { "profilePath", path }, { "overrides", resolved.Select(r => (object)r.type.Name).ToList() } });
            if (gate != null) return gate;
            if (!AuthoringAssets.EnsureParentFolders(path, out var folderError)) return ToolError.Make(ToolErrorCodes.ToolError, folderError);
            if (exists) AssetDatabase.DeleteAsset(path);
            var profile = CreateProfileAsset(path);
            List<object> added;
            using (new AuthoringUndoScope("MCP create volume profile"))
                added = AddResolvedOverrides(profile, resolved);
            SaveProfile(profile);
            var result = DescribeProfile(profile, false);
            result["created"] = path;
            result["added"] = added;
            return result;
        }

        private static object CreateVolume(Dictionary<string, object> args)
        {
            var mode = ToolRegistry.GetString(args, "mode", "global");
            var isGlobal = !string.Equals(mode, "local", StringComparison.OrdinalIgnoreCase);
            var shape = ToolRegistry.GetString(args, "shape", "box");
            var weight = ToolRegistry.GetFloat(args, "weight", 1f);
            if (weight < 0f || weight > 1f) return ToolError.InvalidArgs($"weight must be within 0..1 (got {weight}).");
            var priority = ToolRegistry.GetFloat(args, "priority", 0f);
            var blend = ToolRegistry.GetFloat(args, "blendDistance", 0f);
            if (blend < 0f) return ToolError.InvalidArgs("blendDistance must be >= 0.");

            // Collider size
            var boxSize = new Vector3(10, 10, 10);
            var radius = 10f;
            if (!isGlobal && args.TryGetValue("size", out var sizeRaw) && sizeRaw != null)
            {
                if (SerializedEdit.TryDouble(sizeRaw, out var r)) { radius = (float)r; boxSize = Vector3.one * (float)r; }
                else if (!SerializedEdit.TryVector3(sizeRaw, boxSize, out boxSize, out var sizeError)) return ToolError.InvalidArgs("size: " + sizeError);
            }

            // Target GameObject
            GameObject target = null;
            if (args.TryGetValue("target", out var rawTarget) && rawTarget != null && rawTarget.ToString().Length > 0)
            {
                var o = ResolveHandle(rawTarget, out var why);
                target = o as GameObject ?? (o as Component)?.gameObject;
                if (target == null)
                    return o == null ? ToolError.NotFound($"GameObject {rawTarget}", new[] { why }) : ToolError.InvalidArgs($"'{o.name}' is not a scene GameObject.");
                if (EditorUtility.IsPersistent(target)) return ToolError.InvalidArgs($"'{target.name}' is a prefab asset; pass a scene object (or omit target to create one).");
                if (target.GetComponent<Volume>() != null)
                    return ToolError.InvalidArgs($"'{target.name}' already has a Volume.", null, "Edit its profile with add_override/set_override {target:'" + ObjectRefResolver.HierarchyPath(target) + "'}.");
            }
            var goName = ToolRegistry.GetString(args, "name");
            if (string.IsNullOrEmpty(goName)) goName = target != null ? target.name : (isGlobal ? "Global Volume" : "Local Volume");

            // Profile: existing, new at profilePath, or a default new path.
            VolumeProfile profile = null;
            string newProfilePath = null;
            var profileExists = false;
            if (args.TryGetValue("profile", out var rawProfile) && rawProfile != null && rawProfile.ToString().Length > 0)
            {
                var o = ResolveHandle(rawProfile, out var why);
                profile = o as VolumeProfile;
                if (profile == null)
                    return o == null ? ToolError.NotFound($"VolumeProfile {rawProfile}", new[] { why }) : ToolError.InvalidArgs($"'{o.name}' is a {o.GetType().Name}, not a VolumeProfile.");
            }
            else
            {
                var rawPath = ToolRegistry.GetString(args, "profilePath");
                Dictionary<string, object> pathError;
                if (string.IsNullOrEmpty(rawPath))
                {
                    if (!AuthoringAssets.TryResolveNewAssetPath($"VolumeProfiles/{SafeFileName(goName)} Profile.asset", ".asset", "profilePath", out newProfilePath, out pathError)) return pathError;
                    newProfilePath = UniqueAssetPath(newProfilePath);
                }
                else if (!TryNewAssetPath(args, rawPath, "profilePath", out newProfilePath, out profileExists, out pathError)) return pathError;
            }
            if (!TryResolveOverrides(args.TryGetValue("overrides", out var ov) ? ov as Dictionary<string, object> : null, out var resolved, out var overridesError)) return overridesError;

            var description = $"{(target != null ? $"add a {(isGlobal ? "global" : "local")} Volume to '{target.name}'" : $"create {(isGlobal ? "global" : "local")} Volume GameObject '{goName}'")}"
                              + (profile != null ? $" using profile '{AssetDatabase.GetAssetPath(profile)}'" : $" with new profile '{newProfilePath}'" + (profileExists ? " (REPLACING the existing asset)" : ""))
                              + (resolved.Count > 0 ? $" and {resolved.Count} override(s)" : "");
            var gate = MutationGate.Check(args, "create_volume", description, profileExists,
                () => new Dictionary<string, object> { { "profilePath", profile != null ? AssetDatabase.GetAssetPath(profile) : newProfilePath }, { "overrides", resolved.Select(r => (object)r.type.Name).ToList() } });
            if (gate != null) return gate;

            if (profile == null)
            {
                if (!AuthoringAssets.EnsureParentFolders(newProfilePath, out var folderError)) return ToolError.Make(ToolErrorCodes.ToolError, folderError);
                if (profileExists) AssetDatabase.DeleteAsset(newProfilePath);
                profile = CreateProfileAsset(newProfilePath);
            }

            Volume volume;
            List<object> added;
            using (new AuthoringUndoScope($"MCP create volume {goName}"))
            {
                var go = target;
                if (go == null)
                {
                    go = new GameObject(goName);
                    Undo.RegisterCreatedObjectUndo(go, "Create Volume");
                }
                volume = Undo.AddComponent<Volume>(go);
                volume.isGlobal = isGlobal;
                volume.priority = priority;
                volume.weight = weight;
                volume.blendDistance = blend;
                volume.sharedProfile = profile;
                if (!isGlobal && go.GetComponent<Collider>() == null)
                {
                    if (string.Equals(shape, "sphere", StringComparison.OrdinalIgnoreCase))
                    {
                        var s = Undo.AddComponent<SphereCollider>(go);
                        s.isTrigger = true;
                        s.radius = radius;
                    }
                    else
                    {
                        var b = Undo.AddComponent<BoxCollider>(go);
                        b.isTrigger = true;
                        b.size = boxSize;
                    }
                }
                added = AddResolvedOverrides(profile, resolved);
            }
            SaveProfile(profile);
            if (!EditorApplication.isPlaying) UnityEditor.SceneManagement.EditorSceneManager.MarkSceneDirty(volume.gameObject.scene);

            var result = DescribeVolume(volume);
            result["created"] = true;
            result["addedOverrides"] = added;
            if (newProfilePath != null) result["createdProfile"] = newProfilePath;
            if (GraphicsSettings.currentRenderPipeline == null)
                result["warning"] = "The Built-in pipeline is active: the Volume has no effect until a URP/HDRP asset is assigned (set_pipeline_asset).";
            else AddCameraPostWarning(result);
            return result;
        }

        private static void AddCameraPostWarning(Dictionary<string, object> result)
        {
#if UNITY_MCP_HAS_URP
            var cam = Camera.main;
            if (cam != null && GraphicsSettings.currentRenderPipeline is UnityEngine.Rendering.Universal.UniversalRenderPipelineAsset)
            {
                var data = cam.GetComponent<UnityEngine.Rendering.Universal.UniversalAdditionalCameraData>();
                if (data == null || !data.renderPostProcessing)
                    result["hint"] = $"Post-processing is off on camera '{cam.name}': set_camera {{properties:{{postProcessing:true}}}} to see post-processing overrides.";
            }
#endif
        }

        /// <summary>"Dir/Name.asset" → "Dir/Name 1.asset", … until free (works before the folder exists, unlike GenerateUniqueAssetPath).</summary>
        internal static string UniqueAssetPath(string assetPath)
        {
            if (!AuthoringAssets.Exists(assetPath)) return assetPath;
            var dir = Path.GetDirectoryName(assetPath)?.Replace('\\', '/');
            var name = Path.GetFileNameWithoutExtension(assetPath);
            var ext = Path.GetExtension(assetPath);
            for (var i = 1; i < 1000; i++)
            {
                var candidate = $"{dir}/{name} {i}{ext}";
                if (!AuthoringAssets.Exists(candidate)) return candidate;
            }
            return assetPath;
        }

        internal static string SafeFileName(string s)
        {
            var invalid = Path.GetInvalidFileNameChars();
            var chars = s.Select(c => invalid.Contains(c) || c == '/' || c == '\\' ? '_' : c).ToArray();
            var r = new string(chars).Trim();
            return r.Length == 0 ? "Volume" : r;
        }

        // ── get_profile / add / set / remove override ─────────────────

        private static object GetProfile(Dictionary<string, object> args)
        {
            var profile = ResolveProfile(args, out var volume, out var error);
            if (profile == null) return error;
            var result = DescribeProfile(profile, true);
            if (volume != null) result["volume"] = DescribeVolume(volume);
            return result;
        }

        private static Dictionary<string, object> ParametersArg(Dictionary<string, object> args) =>
            args.TryGetValue("parameters", out var raw) ? raw as Dictionary<string, object> : null;

        private static object AddOverride(Dictionary<string, object> args)
        {
            var profile = ResolveProfile(args, out _, out var error);
            if (profile == null) return error;
            var type = ResolveOverrideType(ToolRegistry.GetString(args, "type"), out error);
            if (type == null) return error;
            if (FindOverride(profile, type) != null)
                return ToolError.InvalidArgs($"'{profile.name}' already has a {type.Name} override.", null, "Change it with set_override {type:'" + type.Name + "', parameters:{…}}.");
            bool? active = args.TryGetValue("active", out var a) && a != null ? ToolRegistry.GetBool(args, "active", true) : (bool?)null;
            var parameters = ParametersArg(args);

            var changes = new List<object>();
            var problems = new List<object>();
            var dryRun = MutationGate.IsDryRun(args);
            VolumeComponent component;
            using (new AuthoringUndoScope($"MCP add volume override {type.Name}"))
                component = AddOverrideCore(profile, type, parameters, active, changes, problems, !dryRun);
            if (problems.Count > 0)
                return PropertyError($"add_override {type.Name}", problems, "Parameter names are the C# field names (get_profile lists them after adding).");
            if (dryRun)
                return new Dictionary<string, object>
                {
                    { "dryRun", true }, { "action", "add_override" },
                    { "would", $"add {type.Name} to '{AssetDatabase.GetAssetPath(profile)}'" + (changes.Count > 0 ? $" with {changes.Count} parameter(s)" : "") },
                    { "changes", changes }, { "note", "Nothing was changed. Re-run without dryRun to apply." }
                };
            SaveProfile(profile);
            var result = new Dictionary<string, object>
            {
                { "added", type.Name },
                { "profile", ObjectRefResolver.Describe(profile) },
                { "changes", changes },
                { "override", DescribeOverride(component, profile.components.IndexOf(component)) }
            };
            if (!OverrideSupportedOnActivePipeline(type)) result["warning"] = $"{type.Name} is not supported on the active render pipeline; it is ignored when rendering.";
            if (changes.Count == 0) result["note"] = "No parameter is overridden yet (all overrideState false): set_override {type, parameters} to change values.";
            return result;
        }

        private static object SetOverride(Dictionary<string, object> args)
        {
            var profile = ResolveProfile(args, out _, out var error);
            if (profile == null) return error;
            var type = ResolveOverrideType(ToolRegistry.GetString(args, "type"), out error);
            if (type == null) return error;
            var component = FindOverride(profile, type);
            if (component == null)
                return ToolError.Make(ToolErrorCodes.ObjectNotFound, $"'{profile.name}' has no {type.Name} override.",
                    "Add it with add_override {type:'" + type.Name + "', parameters:{…}} (it takes the same parameters).", false,
                    new Dictionary<string, object> { { "present", profile.components.Where(c => c != null).Select(c => (object)c.GetType().Name).ToList() } });
            var parameters = ParametersArg(args);
            var hasActive = args.TryGetValue("active", out var a) && a != null;
            if ((parameters == null || parameters.Count == 0) && !hasActive)
                return ToolError.InvalidArgs("Nothing to set: pass parameters {name: value} and/or active.");

            var so = new SerializedObject(component);
            var changes = new List<object>();
            var problems = new List<object>();
            if (!TryApplyParameters(so, component, parameters, changes, problems))
                return PropertyError($"set_override {type.Name}", problems, "get_profile lists every parameter with its type, value and min/max.");
            if (hasActive)
            {
                var activeProp = so.FindProperty("active");
                var before = activeProp.boolValue;
                activeProp.boolValue = ToolRegistry.GetBool(args, "active", true);
                changes.Add(new Dictionary<string, object> { { "parameter", "active" }, { "before", before }, { "after", activeProp.boolValue } });
            }
            var gate = MutationGate.Check(args, "set_override", $"set {changes.Count} value(s) on {type.Name} in '{AssetDatabase.GetAssetPath(profile)}'", false,
                () => new Dictionary<string, object> { { "changes", changes } });
            if (gate != null) return gate;

            using (new AuthoringUndoScope($"MCP set volume override {type.Name}"))
                so.ApplyModifiedProperties();
            EditorUtility.SetDirty(component);
            SaveProfile(profile);
            return new Dictionary<string, object>
            {
                { "set", true },
                { "profile", ObjectRefResolver.Describe(profile) },
                { "changes", changes },
                { "override", DescribeOverride(component, profile.components.IndexOf(component)) }
            };
        }

        private static object RemoveOverride(Dictionary<string, object> args)
        {
            var profile = ResolveProfile(args, out _, out var error);
            if (profile == null) return error;
            var type = ResolveOverrideType(ToolRegistry.GetString(args, "type"), out error);
            if (type == null) return error;
            var component = FindOverride(profile, type);
            if (component == null)
                return ToolError.Make(ToolErrorCodes.ObjectNotFound, $"'{profile.name}' has no {type.Name} override.", null, false,
                    new Dictionary<string, object> { { "present", profile.components.Where(c => c != null).Select(c => (object)c.GetType().Name).ToList() } });
            var index = profile.components.IndexOf(component);
            var gate = MutationGate.Check(args, "remove_override", $"remove {type.Name} from '{AssetDatabase.GetAssetPath(profile)}' (its sub-asset is deleted)", false);
            if (gate != null) return gate;

            using (new AuthoringUndoScope($"MCP remove volume override {type.Name}"))
            {
                var so = new SerializedObject(profile);
                so.Update();
                var list = so.FindProperty("components");
                list.GetArrayElementAtIndex(index).objectReferenceValue = null;
                list.DeleteArrayElementAtIndex(index);
                so.ApplyModifiedProperties();
                Undo.DestroyObjectImmediate(component);
            }
            SaveProfile(profile);
            var result = DescribeProfile(profile, false);
            result["removed"] = type.Name;
            return result;
        }

#else

        private static object ListVolumes(Dictionary<string, object> args) => CoreNotSupported("list_volumes");
        private static object CreateVolume(Dictionary<string, object> args) => CoreNotSupported("create_volume");
        private static object CreateProfile(Dictionary<string, object> args) => CoreNotSupported("create_profile");
        private static object GetProfile(Dictionary<string, object> args) => CoreNotSupported("get_profile");
        private static object ListOverrideTypes(Dictionary<string, object> args) => CoreNotSupported("list_override_types");
        private static object AddOverride(Dictionary<string, object> args) => CoreNotSupported("add_override");
        private static object SetOverride(Dictionary<string, object> args) => CoreNotSupported("set_override");
        private static object RemoveOverride(Dictionary<string, object> args) => CoreNotSupported("remove_override");

#endif
    }
}

#endif
