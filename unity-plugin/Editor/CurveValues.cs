// CurveValues — JSON <-> AnimationCurve / Gradient and the particle-system
// MinMaxCurve / MinMaxGradient structs. SerializedEdit delegates to it for
// SerializedPropertyType.AnimationCurve / Gradient and for Generic properties
// of type "MinMaxCurve" / "MinMaxGradient", and ToolRegistry's serializer
// uses the *ToJson side, so every tool that writes or dumps serialized data
// (manage_gameobject set_properties, manage_scriptable_object, get_object_data,
// manage_particles, manage_cinemachine …) speaks the same compact forms:
//
//   AnimationCurve  number (flat) · preset name ("linear", "fadeOut", "easeInOut",
//                   "easeIn", "easeOut", "bell", "one", "zero") · key list
//                   [[t,v], [t,v,inTangent,outTangent], {time,value,…}] ·
//                   {keys:[…], tangents:"auto"|"linear"|"constant",
//                    preWrapMode, postWrapMode}. Keys without tangents get
//                   clamped-auto (smooth) tangents unless tangents says otherwise.
//   Gradient        color (flat) · stop list [[t,"#hex"], {t,color}, "#hex"(evenly
//                   spaced)] · {colorKeys:[[t,color]…], alphaKeys:[[t,a]…],
//                   mode:"Blend"|"Fixed"|"PerceptualBlend"} · {stops:[…], mode}.
//                   Stop colors carry their alpha into the alpha keys. ≤ 8 keys each.
//   MinMaxCurve     number → Constant · [min,max] → TwoConstants ·
//                   {min,max} → TwoConstants · {constant} · {curve, multiplier}
//                   → Curve · {curveMin, curveMax, multiplier} → TwoCurves ·
//                   a bare curve (key list / preset name) → Curve.
//   MinMaxGradient  color → Color · [colorA, colorB] or {min,max} → TwoColors ·
//                   {gradient} or a bare gradient (stop list / {colorKeys…})
//                   → Gradient · {gradientMin, gradientMax} → TwoGradients ·
//                   {randomColor: gradient} → RandomColor.
//
// The *ToJson output uses the same shapes, so a value read with get round
// trips through set. Raw serialized fields (minMaxState, scalar, maxCurve …)
// are still accepted inside an object for exact control.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using UnityEditor;

using UnityEngine;

namespace UnityMCP
{
    internal static class CurveValues
    {
        public const int MaxGradientKeys = 8;

        // ParticleSystemCurveMode / ParticleSystemGradientMode as serialized in minMaxState.
        public const int CurveConstant = 0, CurveCurve = 1, CurveTwoCurves = 2, CurveTwoConstants = 3;
        public const int GradColor = 0, GradGradient = 1, GradTwoColors = 2, GradTwoGradients = 3, GradRandomColor = 4;

        public static readonly string[] CurvePresets = { "linear", "fadeOut", "fadeIn", "easeInOut", "easeIn", "easeOut", "bell", "one", "zero" };

        private static readonly string[] CurveModeNames = { "constant", "curve", "twoCurves", "twoConstants" };
        private static readonly string[] GradientModeNames = { "color", "gradient", "twoColors", "twoGradients", "randomColor" };

        // ── AnimationCurve ────────────────────────────────────────────

        public static bool TryParseCurve(object value, out AnimationCurve curve, out string error)
        {
            curve = null;
            error = null;
            if (value is AnimationCurve ac) { curve = ac; return true; }
            if (SerializedEdit.TryDouble(value, out var flat))
            {
                curve = new AnimationCurve(new Keyframe(0f, (float)flat), new Keyframe(1f, (float)flat));
                return true;
            }
            if (value is string preset)
                return TryPresetCurve(preset.Trim(), out curve, out error);

            List<object> keys = null;
            string tangents = null;
            object pre = null, post = null;
            if (value is List<object> list) keys = list;
            else if (value is Dictionary<string, object> d)
            {
                if (TryGet(d, "keys", out var k)) keys = k as List<object>;
                if (TryGet(d, "tangents", out var tm)) tangents = tm?.ToString();
                TryGet(d, "preWrapMode", out pre);
                TryGet(d, "postWrapMode", out post);
                if (keys == null)
                {
                    // A single {time,value} key object.
                    if (TryGet(d, "time", out _) || TryGet(d, "t", out _)) keys = new List<object> { d };
                    else
                    {
                        error = "expects a curve: a number, a preset name, a key list [[t,v],…] or {keys:[…]}.";
                        return false;
                    }
                }
            }
            if (keys == null)
            {
                error = $"expects a curve (number, preset name ({string.Join(", ", CurvePresets)}), key list [[t,v],…] or {{keys:[…]}}), got {Describe(value)}.";
                return false;
            }
            if (keys.Count == 0)
            {
                error = "a curve needs at least one key.";
                return false;
            }

            var frames = new List<Keyframe>();
            var explicitTangents = new List<bool>();
            for (var i = 0; i < keys.Count; i++)
            {
                if (!TryParseKey(keys[i], out var key, out var hasTangents, out var keyError))
                {
                    error = $"key {i}: {keyError}";
                    return false;
                }
                frames.Add(key);
                explicitTangents.Add(hasTangents);
            }
            var order = Enumerable.Range(0, frames.Count).OrderBy(i => frames[i].time).ToList();
            curve = new AnimationCurve(order.Select(i => frames[i]).ToArray());

            var mode = (tangents ?? "auto").Trim().ToLowerInvariant();
            AnimationUtility.TangentMode tangentMode;
            switch (mode)
            {
                case "auto": case "smooth": case "clampedauto": tangentMode = AnimationUtility.TangentMode.ClampedAuto; break;
                case "linear": tangentMode = AnimationUtility.TangentMode.Linear; break;
                case "constant": case "step": tangentMode = AnimationUtility.TangentMode.Constant; break;
                case "free": case "explicit": tangentMode = AnimationUtility.TangentMode.Free; break;
                default:
                    error = $"tangents '{tangents}' is not one of auto, linear, constant, free.";
                    return false;
            }
            for (var i = 0; i < order.Count; i++)
            {
                if (explicitTangents[order[i]] && tangents == null) continue;
                if (tangentMode == AnimationUtility.TangentMode.Free) continue;
                AnimationUtility.SetKeyLeftTangentMode(curve, i, tangentMode);
                AnimationUtility.SetKeyRightTangentMode(curve, i, tangentMode);
            }

            if (pre != null)
            {
                if (!TryWrapMode(pre, out var preMode, out error)) return false;
                curve.preWrapMode = preMode;
            }
            if (post != null)
            {
                if (!TryWrapMode(post, out var postMode, out error)) return false;
                curve.postWrapMode = postMode;
            }
            return true;
        }

        private static bool IsNumber(string s) => double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out _);

        private static bool TryWrapMode(object raw, out WrapMode mode, out string error)
        {
            error = null;
            mode = WrapMode.ClampForever;
            var s = raw?.ToString() ?? "";
            if (Enum.TryParse(s, true, out mode)) return true;
            error = $"wrap mode '{s}' is not one of Once, Loop, PingPong, ClampForever.";
            return false;
        }

        private static bool TryParseKey(object raw, out Keyframe key, out bool hasTangents, out string error)
        {
            key = default;
            hasTangents = false;
            error = null;
            if (raw is List<object> l)
            {
                if (l.Count != 2 && l.Count != 4)
                {
                    error = $"a key list needs [time, value] or [time, value, inTangent, outTangent], got {l.Count} numbers.";
                    return false;
                }
                var f = new float[l.Count];
                for (var i = 0; i < l.Count; i++)
                {
                    // Tangents (elements 2–3) may be "Infinity" / "-Infinity" (stepped keys, as CurveToJson writes them).
                    double d;
                    var ok = i >= 2 ? TryNumberOrNonFinite(l[i], out d) && !double.IsNaN(d) : SerializedEdit.TryDouble(l[i], out d) && !double.IsInfinity(d) && !double.IsNaN(d);
                    if (!ok)
                    {
                        error = $"element {i} must be a number, got {Describe(l[i])}.";
                        return false;
                    }
                    f[i] = (float)d;
                }
                key = l.Count == 4 ? new Keyframe(f[0], f[1], f[2], f[3]) : new Keyframe(f[0], f[1]);
                hasTangents = l.Count == 4;
                return true;
            }
            if (raw is Dictionary<string, object> d2)
            {
                if (!Num(d2, out var t, "time", "t") || !Num(d2, out var v, "value", "v"))
                {
                    error = "a key object needs numeric time (or t) and value (or v).";
                    return false;
                }
                key = new Keyframe((float)t, (float)v);
                if (Num(d2, out var it, true, "inTangent")) { key.inTangent = (float)it; hasTangents = true; }
                if (Num(d2, out var ot, true, "outTangent")) { key.outTangent = (float)ot; hasTangents = true; }
                if (Num(d2, out var iw, "inWeight")) { key.inWeight = (float)iw; key.weightedMode = WeightedMode.Both; }
                if (Num(d2, out var ow, "outWeight")) { key.outWeight = (float)ow; key.weightedMode = WeightedMode.Both; }
                return true;
            }
            error = $"expects [time, value] or {{time, value}}, got {Describe(raw)}.";
            return false;
        }

        public static bool TryPresetCurve(string name, out AnimationCurve curve, out string error)
        {
            error = null;
            curve = null;
            switch ((name ?? "").ToLowerInvariant().Replace("_", "").Replace("-", ""))
            {
                case "linear": case "fadein": case "linearup": curve = AnimationCurve.Linear(0f, 0f, 1f, 1f); return true;
                case "fadeout": case "lineardown": case "shrink": curve = AnimationCurve.Linear(0f, 1f, 1f, 0f); return true;
                case "easeinout": case "smooth": curve = AnimationCurve.EaseInOut(0f, 0f, 1f, 1f); return true;
                case "easein":
                    curve = new AnimationCurve(new Keyframe(0f, 0f, 0f, 0f), new Keyframe(1f, 1f, 2f, 2f)); return true;
                case "easeout":
                    curve = new AnimationCurve(new Keyframe(0f, 0f, 2f, 2f), new Keyframe(1f, 1f, 0f, 0f)); return true;
                case "bell": case "fadeinout":
                    curve = new AnimationCurve(new Keyframe(0f, 0f, 0f, 0f), new Keyframe(0.5f, 1f, 0f, 0f), new Keyframe(1f, 0f, 0f, 0f)); return true;
                case "one": case "constant": curve = AnimationCurve.Constant(0f, 1f, 1f); return true;
                case "zero": curve = AnimationCurve.Constant(0f, 1f, 0f); return true;
            }
            var guess = StringSuggest.Closest(name, CurvePresets);
            error = $"'{name}' is not a curve preset" + (guess != null ? $" (did you mean '{guess}'?)" : "") + $"; presets: {string.Join(", ", CurvePresets)} — or pass keys [[t,v],…].";
            return false;
        }

        public static Dictionary<string, object> CurveToJson(AnimationCurve curve)
        {
            if (curve == null) return null;
            var keys = new List<object>();
            foreach (var k in curve.keys)
                keys.Add(new List<object> { R(k.time), R(k.value), Tangent(k.inTangent), Tangent(k.outTangent) });
            var d = new Dictionary<string, object> { { "keys", keys } };
            if (curve.preWrapMode != WrapMode.ClampForever && curve.preWrapMode != WrapMode.Default) d["preWrapMode"] = curve.preWrapMode.ToString();
            if (curve.postWrapMode != WrapMode.ClampForever && curve.postWrapMode != WrapMode.Default) d["postWrapMode"] = curve.postWrapMode.ToString();
            return d;
        }

        // ── Gradient ──────────────────────────────────────────────────

        public static bool TryParseGradient(object value, out Gradient gradient, out string error)
        {
            gradient = null;
            error = null;
            if (value is Gradient g0) { gradient = g0; return true; }

            var mode = GradientMode.Blend;
            List<object> stops = null;
            List<object> colorKeys = null, alphaKeys = null;

            if (value is string || IsColorObject(value) || IsNumberList(value))
            {
                if (!SerializedEdit.TryColor(value, Color.white, out var flat, out error)) return false;
                gradient = Flat(flat);
                return true;
            }
            if (value is List<object> list) stops = list;
            else if (value is Dictionary<string, object> d)
            {
                if (TryGet(d, "mode", out var m) && m != null && !TryGradientMode(m.ToString(), out mode, out error)) return false;
                if (TryGet(d, "stops", out var s)) stops = s as List<object>;
                if (TryGet(d, "colorKeys", out var ck)) colorKeys = ck as List<object>;
                if (TryGet(d, "alphaKeys", out var ak)) alphaKeys = ak as List<object>;
                if (stops == null && colorKeys == null && alphaKeys == null)
                {
                    error = "expects a gradient: a color, a stop list [[t,\"#hex\"],…] or {colorKeys:[[t,color]…], alphaKeys:[[t,a]…], mode}.";
                    return false;
                }
            }
            else
            {
                error = $"expects a gradient (color, stop list or {{colorKeys, alphaKeys}}), got {Describe(value)}.";
                return false;
            }

            var cks = new List<GradientColorKey>();
            var aks = new List<GradientAlphaKey>();
            if (stops != null)
            {
                if (stops.Count == 0) { error = "a gradient needs at least one stop."; return false; }
                for (var i = 0; i < stops.Count; i++)
                {
                    var defaultT = stops.Count == 1 ? 0f : (float)i / (stops.Count - 1);
                    if (!TryParseStop(stops[i], defaultT, out var t, out var c, out var stopError))
                    {
                        error = $"stop {i}: {stopError}";
                        return false;
                    }
                    cks.Add(new GradientColorKey(new Color(c.r, c.g, c.b, 1f), t));
                    aks.Add(new GradientAlphaKey(c.a, t));
                }
                // Collapse a constant alpha to the two ends (fewer keys, same result).
                if (aks.Select(a => a.alpha).Distinct().Count() == 1 && aks.Count > 2)
                    aks = new List<GradientAlphaKey> { new GradientAlphaKey(aks[0].alpha, 0f), new GradientAlphaKey(aks[0].alpha, 1f) };
            }
            if (colorKeys != null)
            {
                cks.Clear();
                for (var i = 0; i < colorKeys.Count; i++)
                {
                    var defaultT = colorKeys.Count == 1 ? 0f : (float)i / (colorKeys.Count - 1);
                    if (!TryParseStop(colorKeys[i], defaultT, out var t, out var c, out var e)) { error = $"colorKeys[{i}]: {e}"; return false; }
                    cks.Add(new GradientColorKey(new Color(c.r, c.g, c.b, 1f), t));
                }
                if (alphaKeys == null && stops == null)
                {
                    aks.Clear();
                    aks.Add(new GradientAlphaKey(1f, 0f));
                    aks.Add(new GradientAlphaKey(1f, 1f));
                }
            }
            if (alphaKeys != null)
            {
                aks.Clear();
                for (var i = 0; i < alphaKeys.Count; i++)
                {
                    var defaultT = alphaKeys.Count == 1 ? 0f : (float)i / (alphaKeys.Count - 1);
                    if (!TryParseAlphaKey(alphaKeys[i], defaultT, out var t, out var a, out var e)) { error = $"alphaKeys[{i}]: {e}"; return false; }
                    aks.Add(new GradientAlphaKey(a, t));
                }
                if (colorKeys == null && stops == null)
                {
                    cks.Add(new GradientColorKey(Color.white, 0f));
                    cks.Add(new GradientColorKey(Color.white, 1f));
                }
            }
            if (cks.Count == 0 || aks.Count == 0) { error = "a gradient needs at least one color key and one alpha key."; return false; }
            if (cks.Count > MaxGradientKeys || aks.Count > MaxGradientKeys)
            {
                error = $"Unity gradients hold at most {MaxGradientKeys} color keys and {MaxGradientKeys} alpha keys (got {cks.Count} color / {aks.Count} alpha).";
                return false;
            }
            gradient = new Gradient { mode = mode };
            gradient.SetKeys(cks.OrderBy(k => k.time).ToArray(), aks.OrderBy(k => k.time).ToArray());
            return true;
        }

        private static Gradient Flat(Color c)
        {
            var g = new Gradient();
            g.SetKeys(new[] { new GradientColorKey(new Color(c.r, c.g, c.b, 1f), 0f), new GradientColorKey(new Color(c.r, c.g, c.b, 1f), 1f) },
                new[] { new GradientAlphaKey(c.a, 0f), new GradientAlphaKey(c.a, 1f) });
            return g;
        }

        private static bool TryGradientMode(string s, out GradientMode mode, out string error)
        {
            error = null;
            if (Enum.TryParse(s.Trim(), true, out mode)) return true;
            var names = Enum.GetNames(typeof(GradientMode));
            var guess = StringSuggest.Closest(s, names);
            error = $"gradient mode '{s}' is not one of {string.Join(", ", names)}" + (guess != null ? $" (did you mean '{guess}'?)" : "") + ".";
            return false;
        }

        private static bool TryParseStop(object raw, float defaultT, out float t, out Color color, out string error)
        {
            t = defaultT;
            color = Color.white;
            error = null;
            if (raw is List<object> l && l.Count == 2 && SerializedEdit.TryDouble(l[0], out var lt) && !(l[0] is string))
            {
                t = (float)lt;
                return SerializedEdit.TryColor(l[1], Color.white, out color, out error);
            }
            if (raw is Dictionary<string, object> d && (d.ContainsKey("color") || d.ContainsKey("c")))
            {
                if (Num(d, out var dt, "t", "time")) t = (float)dt;
                var cv = d.ContainsKey("color") ? d["color"] : d["c"];
                if (!SerializedEdit.TryColor(cv, Color.white, out color, out error)) return false;
                if (Num(d, out var a, "alpha", "a")) color.a = (float)a;
                return true;
            }
            return SerializedEdit.TryColor(raw, Color.white, out color, out error);
        }

        private static bool TryParseAlphaKey(object raw, float defaultT, out float t, out float alpha, out string error)
        {
            t = defaultT;
            alpha = 1f;
            error = null;
            if (raw is List<object> l && l.Count == 2 && SerializedEdit.TryDouble(l[0], out var lt) && SerializedEdit.TryDouble(l[1], out var la))
            {
                t = (float)lt;
                alpha = (float)la;
                return true;
            }
            if (raw is Dictionary<string, object> d && Num(d, out var a, "alpha", "a", "value"))
            {
                if (Num(d, out var dt, "t", "time")) t = (float)dt;
                alpha = (float)a;
                return true;
            }
            if (SerializedEdit.TryDouble(raw, out var bare)) { alpha = (float)bare; return true; }
            error = $"expects [t, alpha] or {{t, alpha}}, got {Describe(raw)}.";
            return false;
        }

        public static Dictionary<string, object> GradientToJson(Gradient g)
        {
            if (g == null) return null;
            var d = new Dictionary<string, object>();
            if (g.mode != GradientMode.Blend) d["mode"] = g.mode.ToString();
            d["colorKeys"] = g.colorKeys.Select(k => (object)new List<object> { R(k.time), ColorToJson(k.color, includeAlpha: false) }).ToList();
            d["alphaKeys"] = g.alphaKeys.Select(k => (object)new List<object> { R(k.time), R(k.alpha) }).ToList();
            return d;
        }

        /// <summary>"#RRGGBB" / "#RRGGBBAA" for LDR colors, [r,g,b,a] for HDR (components above 1).</summary>
        public static object ColorToJson(Color c, bool includeAlpha = true)
        {
            if (c.r > 1f || c.g > 1f || c.b > 1f || c.r < 0f || c.g < 0f || c.b < 0f)
                return includeAlpha ? new List<object> { R(c.r), R(c.g), R(c.b), R(c.a) } : new List<object> { R(c.r), R(c.g), R(c.b) };
            return "#" + (includeAlpha && c.a < 0.9995f ? ColorUtility.ToHtmlStringRGBA(c) : ColorUtility.ToHtmlStringRGB(c));
        }

        // ── Serialized properties ─────────────────────────────────────

#if !UNITY_2022_1_OR_NEWER
        // SerializedProperty.gradientValue became public in 2022.1; it is internal before.
        private static readonly System.Reflection.PropertyInfo GradientValueProperty =
            typeof(SerializedProperty).GetProperty("gradientValue", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
#endif

        public static Gradient GetGradient(SerializedProperty prop)
        {
#if UNITY_2022_1_OR_NEWER
            return prop.gradientValue;
#else
            return GradientValueProperty?.GetValue(prop) as Gradient;
#endif
        }

        public static void SetGradient(SerializedProperty prop, Gradient g)
        {
#if UNITY_2022_1_OR_NEWER
            prop.gradientValue = g;
#else
            GradientValueProperty?.SetValue(prop, g);
#endif
        }

        public static bool TryAssignCurveProperty(SerializedProperty prop, object value, out string error)
        {
            if (!TryParseCurve(value, out var curve, out error)) return false;
            prop.animationCurveValue = curve;
            return true;
        }

        public static bool TryAssignGradientProperty(SerializedProperty prop, object value, out string error)
        {
            if (!TryParseGradient(value, out var g, out error)) return false;
            SetGradient(prop, g);
            return true;
        }

        /// <summary>True for the particle structs this class understands.</summary>
        public static bool IsMinMax(SerializedProperty prop) =>
            prop != null && prop.propertyType == SerializedPropertyType.Generic && (prop.type == "MinMaxCurve" || prop.type == "MinMaxGradient");

        public static bool TryAssignMinMax(SerializedProperty prop, object value, out string error) =>
            prop.type == "MinMaxCurve" ? TryAssignMinMaxCurve(prop, value, out error) : TryAssignMinMaxGradient(prop, value, out error);

        public static bool TryAssignMinMaxCurve(SerializedProperty prop, object value, out string error)
        {
            error = null;
            var state = prop.FindPropertyRelative("minMaxState");
            var scalar = prop.FindPropertyRelative("scalar");
            var minScalar = prop.FindPropertyRelative("minScalar");
            var maxCurve = prop.FindPropertyRelative("maxCurve");
            var minCurve = prop.FindPropertyRelative("minCurve");
            if (state == null || scalar == null || minScalar == null || maxCurve == null || minCurve == null)
            {
                error = $"'{prop.propertyPath}' does not have the expected MinMaxCurve layout.";
                return false;
            }

            if (value is string s0 && !IsNumber(s0))
            {
                if (!TryParseCurve(s0, out var pc, out error)) return false;
                state.intValue = CurveCurve;
                scalar.floatValue = 1f;
                maxCurve.animationCurveValue = pc;
                return true;
            }
            if (SerializedEdit.TryDouble(value, out var constant))
            {
                state.intValue = CurveConstant;
                scalar.floatValue = (float)constant;
                return true;
            }
            if (value is List<object> list)
            {
                if (list.Count == 2 && SerializedEdit.TryDouble(list[0], out var a) && SerializedEdit.TryDouble(list[1], out var b) && !(list[0] is List<object>))
                {
                    state.intValue = CurveTwoConstants;
                    minScalar.floatValue = (float)a;
                    scalar.floatValue = (float)b;
                    return true;
                }
                if (!TryParseCurve(list, out var lc, out error)) return false;
                state.intValue = CurveCurve;
                scalar.floatValue = 1f;
                maxCurve.animationCurveValue = lc;
                return true;
            }
            if (!(value is Dictionary<string, object> d))
            {
                error = $"expects a MinMaxCurve: number (constant), [min,max] (random between two constants), {{curve:[[t,v],…], multiplier}} or {{curveMin, curveMax, multiplier}}, got {Describe(value)}.";
                return false;
            }

            // A bare curve object ({keys:[…]}) means curve mode.
            if (d.ContainsKey("keys"))
            {
                if (!TryParseCurve(d, out var kc, out error)) return false;
                state.intValue = CurveCurve;
                scalar.floatValue = 1f;
                maxCurve.animationCurveValue = kc;
                return true;
            }

            int? mode = null;
            if (TryGet(d, "mode", out var modeRaw) && modeRaw != null)
            {
                if (!TryModeName(modeRaw, CurveModeNames, new Dictionary<string, int> { { "randombetweentwoconstants", 3 }, { "randombetweentwocurves", 2 } }, out var m, out error)) return false;
                mode = m;
            }
            var hasConstant = Num(d, out var cst, "constant", "value");
            var hasMin = TryGet(d, "min", out var minRaw);
            var hasMax = TryGet(d, "max", out var maxRaw);
            var hasCurve = TryGet(d, "curve", out var curveRaw);
            var hasCurveMin = TryGet(d, "curveMin", out var curveMinRaw);
            var hasCurveMax = TryGet(d, "curveMax", out var curveMaxRaw);
            var hasMult = Num(d, out var mult, "multiplier", "scalar");

            var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "mode", "constant", "value", "min", "max", "curve", "curveMin", "curveMax", "multiplier", "scalar" };
            var raw = d.Where(kv => !known.Contains(kv.Key)).ToList();

            if (mode == null)
            {
                if (hasCurveMin || hasCurveMax) mode = CurveTwoCurves;
                else if (hasCurve) mode = CurveCurve;
                else if (hasMin || hasMax) mode = CurveTwoConstants;
                else if (hasConstant) mode = CurveConstant;
            }

            if (mode != null)
            {
                switch (mode.Value)
                {
                    case CurveConstant:
                        if (hasConstant) scalar.floatValue = (float)cst;
                        else if (hasMult) scalar.floatValue = (float)mult;
                        break;
                    case CurveTwoConstants:
                        if (hasMin) { if (!SerializedEdit.TryDouble(minRaw, out var mn)) { error = "min must be a number."; return false; } minScalar.floatValue = (float)mn; }
                        if (hasMax) { if (!SerializedEdit.TryDouble(maxRaw, out var mx)) { error = "max must be a number."; return false; } scalar.floatValue = (float)mx; }
                        break;
                    case CurveCurve:
                        if (hasCurve) { if (!TryParseCurve(curveRaw, out var c1, out error)) { error = "curve: " + error; return false; } maxCurve.animationCurveValue = c1; }
                        scalar.floatValue = hasMult ? (float)mult : (hasCurve ? 1f : scalar.floatValue);
                        break;
                    case CurveTwoCurves:
                        if (hasCurveMin) { if (!TryParseCurve(curveMinRaw, out var c2, out error)) { error = "curveMin: " + error; return false; } minCurve.animationCurveValue = c2; }
                        if (hasCurveMax || hasCurve) { if (!TryParseCurve(hasCurveMax ? curveMaxRaw : curveRaw, out var c3, out error)) { error = "curveMax: " + error; return false; } maxCurve.animationCurveValue = c3; }
                        scalar.floatValue = hasMult ? (float)mult : ((hasCurveMin || hasCurveMax) ? 1f : scalar.floatValue);
                        break;
                }
                state.intValue = mode.Value;
            }
            else if (hasMult) scalar.floatValue = (float)mult;

            // Raw serialized fields (minMaxState, scalar, minScalar, maxCurve, minCurve).
            foreach (var kv in raw)
            {
                var child = SerializedEdit.FindRelative(prop, kv.Key);
                if (child == null)
                {
                    var guess = StringSuggest.Closest(kv.Key, known.Concat(new[] { "minMaxState", "minScalar", "maxCurve", "minCurve" }));
                    error = $"MinMaxCurve has no field '{kv.Key}'" + (guess != null ? $" (did you mean '{guess}'?)" : "") + "; use constant, min/max, curve, curveMin/curveMax, multiplier or mode.";
                    return false;
                }
                if (!SerializedEdit.TryAssign(child, kv.Value, out var inner)) { error = $"{kv.Key}: {inner}"; return false; }
            }
            if (mode == null && raw.Count == 0 && !hasMult)
            {
                error = "empty MinMaxCurve object: pass constant, min/max, curve or curveMin/curveMax.";
                return false;
            }
            return true;
        }

        public static bool TryAssignMinMaxGradient(SerializedProperty prop, object value, out string error)
        {
            error = null;
            var state = prop.FindPropertyRelative("minMaxState");
            var minColor = prop.FindPropertyRelative("minColor");
            var maxColor = prop.FindPropertyRelative("maxColor");
            var minGradient = prop.FindPropertyRelative("minGradient");
            var maxGradient = prop.FindPropertyRelative("maxGradient");
            if (state == null || minColor == null || maxColor == null || minGradient == null || maxGradient == null)
            {
                error = $"'{prop.propertyPath}' does not have the expected MinMaxGradient layout.";
                return false;
            }

            if (value is string || IsColorObject(value) || IsNumberList(value))
            {
                if (!SerializedEdit.TryColor(value, maxColor.colorValue, out var c, out error)) return false;
                state.intValue = GradColor;
                maxColor.colorValue = c;
                return true;
            }
            if (value is List<object> list)
            {
                if (list.Count == 2 && IsPlainColor(list[0]) && IsPlainColor(list[1]))
                {
                    if (!SerializedEdit.TryColor(list[0], minColor.colorValue, out var a, out error)) return false;
                    if (!SerializedEdit.TryColor(list[1], maxColor.colorValue, out var b, out error)) return false;
                    state.intValue = GradTwoColors;
                    minColor.colorValue = a;
                    maxColor.colorValue = b;
                    return true;
                }
                if (!TryParseGradient(list, out var lg, out error)) return false;
                state.intValue = GradGradient;
                SetGradient(maxGradient, lg);
                return true;
            }
            if (!(value is Dictionary<string, object> d))
            {
                error = $"expects a MinMaxGradient: color, [colorA, colorB], {{gradient:…}}, {{gradientMin, gradientMax}} or {{randomColor:…}}, got {Describe(value)}.";
                return false;
            }
            if (d.ContainsKey("colorKeys") || d.ContainsKey("alphaKeys") || d.ContainsKey("stops"))
            {
                if (!TryParseGradient(d, out var bg, out error)) return false;
                state.intValue = GradGradient;
                SetGradient(maxGradient, bg);
                return true;
            }

            int? mode = null;
            if (TryGet(d, "mode", out var modeRaw) && modeRaw != null)
            {
                if (!TryModeName(modeRaw, GradientModeNames, new Dictionary<string, int> { { "randombetweentwocolors", 2 }, { "randombetweentwogradients", 3 } }, out var m, out error)) return false;
                mode = m;
            }
            var hasColor = TryGet(d, "color", out var colorRaw);
            var hasMin = TryGet(d, "min", out var minRaw);
            var hasMax = TryGet(d, "max", out var maxRaw);
            var hasGradient = TryGet(d, "gradient", out var gradRaw);
            var hasGMin = TryGet(d, "gradientMin", out var gMinRaw);
            var hasGMax = TryGet(d, "gradientMax", out var gMaxRaw);
            var hasRandom = TryGet(d, "randomColor", out var randRaw);
            var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "mode", "color", "min", "max", "gradient", "gradientMin", "gradientMax", "randomColor" };
            var raw = d.Where(kv => !known.Contains(kv.Key)).ToList();

            if (mode == null)
            {
                if (hasRandom) mode = GradRandomColor;
                else if (hasGMin || hasGMax) mode = GradTwoGradients;
                else if (hasGradient) mode = GradGradient;
                else if (hasMin || hasMax) mode = GradTwoColors;
                else if (hasColor) mode = GradColor;
            }
            if (mode != null)
            {
                switch (mode.Value)
                {
                    case GradColor:
                        if (hasColor && !AssignColor(maxColor, colorRaw, "color", out error)) return false;
                        break;
                    case GradTwoColors:
                        if (hasMin && !AssignColor(minColor, minRaw, "min", out error)) return false;
                        if (hasMax && !AssignColor(maxColor, maxRaw, "max", out error)) return false;
                        break;
                    case GradGradient:
                        if (hasGradient && !AssignGradient(maxGradient, gradRaw, "gradient", out error)) return false;
                        break;
                    case GradTwoGradients:
                        if (hasGMin && !AssignGradient(minGradient, gMinRaw, "gradientMin", out error)) return false;
                        if ((hasGMax || hasGradient) && !AssignGradient(maxGradient, hasGMax ? gMaxRaw : gradRaw, "gradientMax", out error)) return false;
                        break;
                    case GradRandomColor:
                        if ((hasRandom || hasGradient) && !AssignGradient(maxGradient, hasRandom ? randRaw : gradRaw, "randomColor", out error)) return false;
                        break;
                }
                state.intValue = mode.Value;
            }
            foreach (var kv in raw)
            {
                var child = SerializedEdit.FindRelative(prop, kv.Key);
                if (child == null)
                {
                    var guess = StringSuggest.Closest(kv.Key, known.Concat(new[] { "minMaxState", "minColor", "maxColor", "minGradient", "maxGradient" }));
                    error = $"MinMaxGradient has no field '{kv.Key}'" + (guess != null ? $" (did you mean '{guess}'?)" : "") + "; use color, min/max, gradient, gradientMin/gradientMax, randomColor or mode.";
                    return false;
                }
                if (!SerializedEdit.TryAssign(child, kv.Value, out var inner)) { error = $"{kv.Key}: {inner}"; return false; }
            }
            if (mode == null && raw.Count == 0)
            {
                error = "empty MinMaxGradient object: pass color, min/max, gradient, gradientMin/gradientMax or randomColor.";
                return false;
            }
            return true;
        }

        private static bool AssignColor(SerializedProperty p, object raw, string label, out string error)
        {
            if (!SerializedEdit.TryColor(raw, p.colorValue, out var c, out error)) { error = $"{label}: {error}"; return false; }
            p.colorValue = c;
            return true;
        }

        private static bool AssignGradient(SerializedProperty p, object raw, string label, out string error)
        {
            if (!TryParseGradient(raw, out var g, out error)) { error = $"{label}: {error}"; return false; }
            SetGradient(p, g);
            return true;
        }

        private static bool TryModeName(object raw, string[] names, Dictionary<string, int> aliases, out int mode, out string error)
        {
            error = null;
            mode = -1;
            if (SerializedEdit.TryLong(raw, out var n) && n >= 0 && n < names.Length) { mode = (int)n; return true; }
            var s = raw.ToString().Trim();
            var key = s.Replace("_", "").Replace(" ", "").ToLowerInvariant();
            for (var i = 0; i < names.Length; i++)
                if (names[i].ToLowerInvariant() == key) { mode = i; return true; }
            if (aliases.TryGetValue(key, out mode)) return true;
            var guess = StringSuggest.Closest(s, names);
            error = $"mode '{s}' is not one of {string.Join(", ", names)}" + (guess != null ? $" (did you mean '{guess}'?)" : "") + ".";
            return false;
        }

        /// <summary>Compact JSON of a serialized MinMaxCurve / MinMaxGradient (same shapes TryAssignMinMax accepts).</summary>
        public static object MinMaxToJson(SerializedProperty prop)
        {
            if (prop.type == "MinMaxCurve")
            {
                var state = prop.FindPropertyRelative("minMaxState")?.intValue ?? 0;
                var scalar = prop.FindPropertyRelative("scalar")?.floatValue ?? 0f;
                var minScalar = prop.FindPropertyRelative("minScalar")?.floatValue ?? 0f;
                switch (state)
                {
                    case CurveConstant: return R(scalar);
                    case CurveTwoConstants: return new Dictionary<string, object> { { "min", R(minScalar) }, { "max", R(scalar) } };
                    case CurveCurve:
                        return new Dictionary<string, object>
                        {
                            { "curve", CurveToJson(prop.FindPropertyRelative("maxCurve").animationCurveValue) },
                            { "multiplier", R(scalar) }
                        };
                    default:
                        return new Dictionary<string, object>
                        {
                            { "curveMin", CurveToJson(prop.FindPropertyRelative("minCurve").animationCurveValue) },
                            { "curveMax", CurveToJson(prop.FindPropertyRelative("maxCurve").animationCurveValue) },
                            { "multiplier", R(scalar) }
                        };
                }
            }
            if (prop.type == "MinMaxGradient")
            {
                var state = prop.FindPropertyRelative("minMaxState")?.intValue ?? 0;
                switch (state)
                {
                    case GradColor: return ColorToJson(prop.FindPropertyRelative("maxColor").colorValue);
                    case GradTwoColors:
                        return new Dictionary<string, object>
                        {
                            { "min", ColorToJson(prop.FindPropertyRelative("minColor").colorValue) },
                            { "max", ColorToJson(prop.FindPropertyRelative("maxColor").colorValue) }
                        };
                    case GradGradient: return new Dictionary<string, object> { { "gradient", GradientToJson(GetGradient(prop.FindPropertyRelative("maxGradient"))) } };
                    case GradTwoGradients:
                        return new Dictionary<string, object>
                        {
                            { "gradientMin", GradientToJson(GetGradient(prop.FindPropertyRelative("minGradient"))) },
                            { "gradientMax", GradientToJson(GetGradient(prop.FindPropertyRelative("maxGradient"))) }
                        };
                    default: return new Dictionary<string, object> { { "randomColor", GradientToJson(GetGradient(prop.FindPropertyRelative("maxGradient"))) } };
                }
            }
            return null;
        }

        // ── helpers ───────────────────────────────────────────────────

        private static bool IsColorObject(object v) =>
            v is Dictionary<string, object> d && d.Count > 0 && d.Keys.All(k => k.Length == 1 && "rgbaRGBA".IndexOf(k[0]) >= 0);

        private static bool IsNumberList(object v) =>
            v is List<object> l && (l.Count == 3 || l.Count == 4) && l.All(x => !(x is string) && SerializedEdit.TryDouble(x, out _));

        private static bool IsPlainColor(object v) => v is string || IsColorObject(v) || IsNumberList(v);

        private static bool TryGet(Dictionary<string, object> d, string key, out object value)
        {
            foreach (var kv in d)
                if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase)) { value = kv.Value; return true; }
            value = null;
            return false;
        }

        private static bool Num(Dictionary<string, object> d, out double value, params string[] keys) => Num(d, out value, false, keys);

        private static bool Num(Dictionary<string, object> d, out double value, bool allowInfinite, params string[] keys)
        {
            foreach (var k in keys)
                if (TryGet(d, k, out var raw) && raw != null && !(raw is Dictionary<string, object>) && !(raw is List<object>)
                    && (allowInfinite ? TryNumberOrNonFinite(raw, out value) && !double.IsNaN(value) : SerializedEdit.TryDouble(raw, out value)))
                    return true;
            value = 0;
            return false;
        }

        internal static double R(float f) => Math.Round(f, 4);

        /// <summary>
        /// A tangent for JSON: stepped (constant) keys have infinite tangents, which JSON
        /// cannot carry as numbers — they become "Infinity" / "-Infinity" (and "NaN"), the
        /// same strings TryParseCurve accepts back.
        /// </summary>
        internal static object Tangent(float f) => (object)MiniJSON.NonFiniteToken(f) ?? R(f);

        /// <summary>A number, or one of the non-finite strings "Infinity" / "+Infinity" / "-Infinity" / "inf" / "NaN" (any case).</summary>
        internal static bool TryNumberOrNonFinite(object raw, out double value)
        {
            if (raw is string s)
            {
                switch (s.Trim().ToLowerInvariant())
                {
                    case "infinity": case "+infinity": case "inf": case "+inf": value = double.PositiveInfinity; return true;
                    case "-infinity": case "-inf": value = double.NegativeInfinity; return true;
                    case "nan": value = double.NaN; return true;
                }
            }
            return SerializedEdit.TryDouble(raw, out value);
        }

        private static string Describe(object value)
        {
            if (value == null) return "null";
            if (value is string s) return $"\"{(s.Length > 60 ? s.Substring(0, 60) + "…" : s)}\"";
            if (value is Dictionary<string, object>) return "an object";
            if (value is List<object>) return "an array";
            return Convert.ToString(value, CultureInfo.InvariantCulture);
        }
    }
}

#endif
