// ParticleModules — the friendly-name layer over a ParticleSystem's serialized
// module data. Each module ("emission", "shape", "colorOverLifetime", …) maps
// to its serialized struct ("EmissionModule", "ShapeModule", "ColorModule", …)
// with aliases for the runtime-API names agents know ("rateOverTime" is
// already the serialized name; "shapeType" → "type", "maxParticles" →
// "InitialModule.maxNumParticles", "simulationSpace" → "moveWithTransform").
// Values are written through SerializedEdit (CurveValues handles MinMaxCurve /
// MinMaxGradient), so a set is one Undo step and unknown names get a
// did-you-mean. Integer-backed enums (shape type, render mode, …) accept
// their enum names.

#if UNITY_EDITOR && UNITY_MCP_HAS_PARTICLESYSTEM

using System;
using System.Collections.Generic;
using System.Linq;

using UnityEditor;

using UnityEngine;

namespace UnityMCP
{
    internal sealed class ParticleModuleInfo
    {
        /// <summary>Friendly name ("emission").</summary>
        public string Name;
        /// <summary>Serialized struct ("EmissionModule"); "InitialModule" for main; null for the renderer component.</summary>
        public string Prefix;
        /// <summary>Unity's runtime-API name ("emission" → ParticleSystem.emission), for docs.</summary>
        public string ApiName;
        /// <summary>friendly key → path. Paths starting with "/" are absolute (top-level ParticleSystem fields), others are relative to Prefix.</summary>
        public Dictionary<string, string> Aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        /// <summary>relative (or "/absolute") path → enum type name in UnityEngine (Integer-backed enums).</summary>
        public Dictionary<string, string> Enums = new Dictionary<string, string>(StringComparer.Ordinal);
        /// <summary>main: absolute top-level fields that belong to this module.</summary>
        public string[] TopLevel = Array.Empty<string>();
        public bool IsRenderer => Prefix == null;
        public bool HasEnabled => Prefix != null && Prefix != "InitialModule";
    }

    internal static class ParticleModules
    {
        public static readonly List<ParticleModuleInfo> All = Build();

        public static IEnumerable<string> Names => All.Select(m => m.Name);

        private static ParticleModuleInfo M(string name, string prefix, params (string alias, string path)[] aliases)
        {
            var m = new ParticleModuleInfo { Name = name, Prefix = prefix, ApiName = name };
            foreach (var (a, p) in aliases) m.Aliases[a] = p;
            return m;
        }

        private static List<ParticleModuleInfo> Build()
        {
            var main = M("main", "InitialModule",
                ("duration", "/lengthInSec"), ("loop", "/looping"), ("looping", "/looping"), ("prewarm", "/prewarm"),
                ("startDelay", "/startDelay"), ("playOnAwake", "/playOnAwake"), ("simulationSpeed", "/simulationSpeed"),
                ("simulationSpace", "/moveWithTransform"), ("customSimulationSpace", "/moveWithCustomTransform"),
                ("scalingMode", "/scalingMode"), ("stopAction", "/stopAction"), ("cullingMode", "/cullingMode"),
                ("ringBufferMode", "/ringBufferMode"), ("ringBufferLoopRange", "/ringBufferLoopRange"),
                ("useUnscaledTime", "/useUnscaledTime"), ("autoRandomSeed", "/autoRandomSeed"), ("randomSeed", "/randomSeed"),
                ("emitterVelocityMode", "/emitterVelocityMode"),
                ("maxParticles", "maxNumParticles"), ("startSize3D", "size3D"), ("startSizeX", "startSize"),
                ("startRotation3D", "rotation3D"), ("startRotationZ", "startRotation"), ("flipRotation", "randomizeRotationDirection"));
            main.ApiName = "main";
            main.TopLevel = new[] { "lengthInSec", "looping", "prewarm", "startDelay", "playOnAwake", "simulationSpeed", "moveWithTransform", "moveWithCustomTransform",
                "scalingMode", "stopAction", "cullingMode", "ringBufferMode", "useUnscaledTime", "autoRandomSeed", "randomSeed", "emitterVelocityMode" };
            main.Enums["/moveWithTransform"] = "ParticleSystemSimulationSpace";
            main.Enums["/scalingMode"] = "ParticleSystemScalingMode";
            main.Enums["/stopAction"] = "ParticleSystemStopAction";
            main.Enums["/cullingMode"] = "ParticleSystemCullingMode";
            main.Enums["/ringBufferMode"] = "ParticleSystemRingBufferMode";
            main.Enums["/emitterVelocityMode"] = "ParticleSystemEmitterVelocityMode";
            main.Enums["gravitySource"] = "ParticleSystemGravitySource";

            var emission = M("emission", "EmissionModule", ("bursts", "m_Bursts"), ("burstCount", "m_BurstCount"));

            var shape = M("shape", "ShapeModule",
                ("shapeType", "type"), ("radius", "radius.value"), ("radiusMode", "radius.mode"), ("radiusSpread", "radius.spread"), ("radiusSpeed", "radius.speed"),
                ("arc", "arc.value"), ("arcMode", "arc.mode"), ("arcSpread", "arc.spread"), ("arcSpeed", "arc.speed"),
                ("position", "m_Position"), ("rotation", "m_Rotation"), ("scale", "m_Scale"),
                ("mesh", "m_Mesh"), ("meshRenderer", "m_MeshRenderer"), ("skinnedMeshRenderer", "m_SkinnedMeshRenderer"),
                ("sprite", "m_Sprite"), ("spriteRenderer", "m_SpriteRenderer"), ("texture", "m_Texture"),
                ("meshShapeType", "placementMode"), ("meshMaterialIndex", "m_MeshMaterialIndex"), ("useMeshMaterialIndex", "m_UseMeshMaterialIndex"),
                ("useMeshColors", "m_UseMeshColors"), ("normalOffset", "m_MeshNormalOffset"), ("meshSpawnMode", "m_MeshSpawn.mode"));
            shape.Enums["type"] = "ParticleSystemShapeType";
            shape.Enums["placementMode"] = "ParticleSystemMeshShapeType";
            shape.Enums["radius.mode"] = "ParticleSystemShapeMultiModeValue";
            shape.Enums["arc.mode"] = "ParticleSystemShapeMultiModeValue";
            shape.Enums["m_MeshSpawn.mode"] = "ParticleSystemShapeMultiModeValue";
            shape.Enums["m_TextureClipChannel"] = "ParticleSystemShapeTextureChannel";

            var velocity = M("velocityOverLifetime", "VelocityModule", ("space", "inWorldSpace"), ("radialSpeed", "radial"));
            var limit = M("limitVelocityOverLifetime", "ClampVelocityModule",
                ("limit", "magnitude"), ("limitX", "x"), ("limitY", "y"), ("limitZ", "z"), ("separateAxes", "separateAxis"), ("space", "inWorldSpace"));
            var inherit = M("inheritVelocity", "InheritVelocityModule", ("mode", "m_Mode"), ("curve", "m_Curve"));
            inherit.Enums["m_Mode"] = "ParticleSystemInheritVelocityMode";
            var lifetimeBySpeed = M("lifetimeByEmitterSpeed", "LifetimeByEmitterSpeedModule", ("curve", "m_Curve"), ("range", "m_Range"));
            var force = M("forceOverLifetime", "ForceModule", ("space", "inWorldSpace"), ("randomized", "randomizePerFrame"));
            var color = M("colorOverLifetime", "ColorModule", ("color", "gradient"));
            var colorBySpeed = M("colorBySpeed", "ColorBySpeedModule", ("color", "gradient"));
            var size = M("sizeOverLifetime", "SizeModule", ("size", "curve"), ("x", "curve"));
            var sizeBySpeed = M("sizeBySpeed", "SizeBySpeedModule", ("size", "curve"), ("x", "curve"));
            var rotation = M("rotationOverLifetime", "RotationModule", ("angularVelocity", "curve"), ("z", "curve"));
            var rotationBySpeed = M("rotationBySpeed", "RotationBySpeedModule", ("angularVelocity", "curve"), ("z", "curve"));
            var external = M("externalForces", "ExternalForcesModule", ("multiplier", "multiplierCurve"));
            external.Enums["influenceFilter"] = "ParticleSystemGameObjectFilter";
            var noise = M("noise", "NoiseModule", ("strengthX", "strength"), ("octaveCount", "octaves"), ("separateAxes", "separateAxes"));
            noise.Enums["quality"] = "ParticleSystemNoiseQuality";
            var collision = M("collision", "CollisionModule",
                ("mode", "collisionMode"), ("dampen", "m_Dampen"), ("bounce", "m_Bounce"), ("lifetimeLoss", "m_EnergyLossOnCollision"),
                ("planes", "m_Planes"), ("sendCollisionMessages", "collisionMessages"), ("enableDynamicColliders", "collidesWithDynamic"));
            collision.Enums["type"] = "ParticleSystemCollisionType";
            collision.Enums["collisionMode"] = "ParticleSystemCollisionMode";
            collision.Enums["quality"] = "ParticleSystemCollisionQuality";
            var trigger = M("trigger", "TriggerModule", ("colliders", "primitives"));
            foreach (var t in new[] { "inside", "outside", "enter", "exit" }) trigger.Enums[t] = "ParticleSystemOverlapAction";
            trigger.Enums["colliderQueryMode"] = "ParticleSystemColliderQueryMode";
            var sub = M("subEmitters", "SubModule");
            var uv = M("textureSheetAnimation", "UVModule",
                ("numTilesX", "tilesX"), ("numTilesY", "tilesY"), ("animation", "animationType"), ("cycleCount", "cycles"));
            uv.Enums["mode"] = "ParticleSystemAnimationMode";
            uv.Enums["timeMode"] = "ParticleSystemAnimationTimeMode";
            uv.Enums["animationType"] = "ParticleSystemAnimationType";
            uv.Enums["rowMode"] = "ParticleSystemAnimationRowMode";
            var lights = M("lights", "LightsModule",
                ("useRandomDistribution", "randomDistribution"), ("useParticleColor", "color"), ("sizeAffectsRange", "range"),
                ("alphaAffectsIntensity", "intensity"), ("rangeMultiplier", "rangeCurve"), ("intensityMultiplier", "intensityCurve"));
            var trails = M("trails", "TrailModule");
            trails.Enums["mode"] = "ParticleSystemTrailMode";
            trails.Enums["textureMode"] = "ParticleSystemTrailTextureMode";
            var custom = M("customData", "CustomDataModule");
            custom.Enums["mode0"] = "ParticleSystemCustomDataMode";
            custom.Enums["mode1"] = "ParticleSystemCustomDataMode";

            var renderer = M("renderer", null,
                ("renderMode", "m_RenderMode"), ("alignment", "m_RenderAlignment"), ("renderAlignment", "m_RenderAlignment"),
                ("sortMode", "m_SortMode"), ("shadowCastingMode", "m_CastShadows"), ("castShadows", "m_CastShadows"),
                ("meshDistribution", "m_MeshDistribution"));
            renderer.Enums["m_RenderMode"] = "ParticleSystemRenderMode";
            renderer.Enums["m_RenderAlignment"] = "ParticleSystemRenderSpace";
            renderer.Enums["m_SortMode"] = "ParticleSystemSortMode";
            renderer.Enums["m_MeshDistribution"] = "ParticleSystemMeshDistribution";

            velocity.ApiName = "velocityOverLifetime";
            return new List<ParticleModuleInfo>
            {
                main, emission, shape, velocity, limit, inherit, lifetimeBySpeed, force, color, colorBySpeed, size, sizeBySpeed,
                rotation, rotationBySpeed, external, noise, collision, trigger, sub, uv, lights, trails, custom, renderer
            };
        }

        /// <summary>Module by friendly name, serialized struct name or common synonym (case-insensitive).</summary>
        public static ParticleModuleInfo Find(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            var n = name.Trim();
            var m = All.FirstOrDefault(x => string.Equals(x.Name, n, StringComparison.OrdinalIgnoreCase))
                ?? All.FirstOrDefault(x => x.Prefix != null && string.Equals(x.Prefix, n, StringComparison.OrdinalIgnoreCase));
            if (m != null) return m;
            switch (n.ToLowerInvariant())
            {
                case "initial": case "initialmodule": return Find("main");
                case "velocity": return Find("velocityOverLifetime");
                case "limitvelocity": case "clampvelocity": return Find("limitVelocityOverLifetime");
                case "force": return Find("forceOverLifetime");
                case "color": return Find("colorOverLifetime");
                case "size": return Find("sizeOverLifetime");
                case "rotation": return Find("rotationOverLifetime");
                case "texturesheet": case "uv": return Find("textureSheetAnimation");
                case "light": return Find("lights");
                case "trail": return Find("trails");
                case "sub": case "subemitter": return Find("subEmitters");
                case "particlesystemrenderer": return Find("renderer");
            }
            return null;
        }

        public static Dictionary<string, object> UnknownModule(string name)
        {
            var guess = StringSuggest.Closest(name ?? "", Names);
            return ToolError.Make(ToolErrorCodes.InvalidArgs,
                $"Unknown particle module '{name}'" + (guess != null ? $" — did you mean '{guess}'?" : "."),
                "Modules: " + string.Join(", ", Names),
                false,
                guess != null ? new Dictionary<string, object> { { "didYouMean", guess } } : null);
        }

        // ── Path resolution ───────────────────────────────────────────

        /// <summary>Absolute serialized path for a module-relative path ("/x" = top level).</summary>
        public static string Absolute(ParticleModuleInfo m, string rel)
        {
            if (rel.StartsWith("/", StringComparison.Ordinal)) return rel.Substring(1);
            return m.IsRenderer ? rel : m.Prefix + "." + rel;
        }

        /// <summary>
        /// Resolve a friendly key within a module to a serialized property.
        /// Order: alias → exact relative path → m_-prefixed → case-insensitive
        /// child name → (main) top-level field. Null + did-you-mean problem on a miss.
        /// </summary>
        public static SerializedProperty Resolve(SerializedObject so, ParticleModuleInfo m, string key, out string enumType, out Dictionary<string, object> problem)
        {
            enumType = null;
            problem = null;
            var k = (key ?? "").Trim();
            SerializedProperty p = null;
            string rel = null;
            if (m.Aliases.TryGetValue(k, out var aliased))
            {
                rel = aliased;
                p = so.FindProperty(Absolute(m, aliased));
            }
            if (p == null)
            {
                var normalized = SerializedEdit.NormalizePath(k);
                foreach (var candidate in new[] { normalized, MPrefixed(normalized) })
                {
                    if (candidate == null) continue;
                    p = so.FindProperty(Absolute(m, candidate));
                    if (p != null) { rel = candidate; break; }
                }
            }
            if (p == null)
            {
                // Case-insensitive match on the first segment ("RateOverTime", "startcolor").
                var dot = k.IndexOf('.');
                var head = dot < 0 ? k : k.Substring(0, dot);
                var tail = dot < 0 ? "" : k.Substring(dot);
                foreach (var child in ChildNames(so, m))
                {
                    var bare = child.StartsWith("m_", StringComparison.Ordinal) ? child.Substring(2) : child;
                    if (!string.Equals(child, head, StringComparison.OrdinalIgnoreCase) && !string.Equals(bare, head, StringComparison.OrdinalIgnoreCase))
                        continue;
                    var candidate = child + tail;
                    p = so.FindProperty(Absolute(m, candidate));
                    if (p != null) { rel = candidate; break; }
                    if (m.Name == "main")
                    {
                        p = so.FindProperty(candidate);
                        if (p != null) { rel = "/" + candidate; break; }
                    }
                }
            }
            if (p == null && m.Name == "main")
            {
                p = SerializedEdit.FindProperty(so, k);
                if (p != null) rel = "/" + p.propertyPath;
            }
            if (p == null)
            {
                var options = m.Aliases.Keys.Concat(ChildNames(so, m).Select(Friendly)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                var guess = StringSuggest.Closest(k, options);
                problem = new Dictionary<string, object>
                {
                    { "module", m.Name },
                    { "property", key },
                    { "error", $"module '{m.Name}' has no property '{key}'" + (guess != null ? $" — did you mean '{guess}'?" : ".") },
                    { "validProperties", options.Cast<object>().ToList() }
                };
                if (guess != null) problem["didYouMean"] = guess;
                return null;
            }
            if (rel != null && m.Enums.TryGetValue(rel, out var et)) enumType = et;
            return p;
        }

        private static string MPrefixed(string rel)
        {
            if (string.IsNullOrEmpty(rel) || rel.StartsWith("m_", StringComparison.Ordinal)) return null;
            return "m_" + char.ToUpperInvariant(rel[0]) + rel.Substring(1);
        }

        /// <summary>"m_Bounce" → "bounce", "startLifetime" → "startLifetime".</summary>
        public static string Friendly(string serializedName)
        {
            if (string.IsNullOrEmpty(serializedName)) return serializedName;
            var s = serializedName.StartsWith("m_", StringComparison.Ordinal) ? serializedName.Substring(2) : serializedName;
            return s.Length == 0 ? s : char.ToLowerInvariant(s[0]) + s.Substring(1);
        }

        /// <summary>Direct child field names of a module (relative), plus the main module's top-level fields.</summary>
        public static List<string> ChildNames(SerializedObject so, ParticleModuleInfo m)
        {
            var names = new List<string>();
            if (m.IsRenderer)
            {
                var it = so.GetIterator();
                if (it.NextVisible(true))
                {
                    do { names.Add(it.name); } while (it.NextVisible(false));
                }
                return names;
            }
            var root = so.FindProperty(m.Prefix);
            if (root != null)
            {
                var it = root.Copy();
                var end = root.GetEndProperty();
                if (it.Next(true))
                {
                    do
                    {
                        if (SerializedProperty.EqualContents(it, end)) break;
                        names.Add(it.name);
                    } while (it.Next(false));
                }
            }
            if (m.Name == "main") names.AddRange(m.TopLevel);
            return names;
        }

        /// <summary>Integer-backed enum name → value (case-insensitive), with did-you-mean.</summary>
        public static bool TryEnumValue(string enumTypeName, object value, out object converted, out string error)
        {
            converted = value;
            error = null;
            if (!(value is string s)) return true;
            if (long.TryParse(s.Trim(), out _)) return true;
            var type = typeof(ParticleSystem).Assembly.GetType("UnityEngine." + enumTypeName) ?? typeof(Renderer).Assembly.GetType("UnityEngine." + enumTypeName);
            if (type == null || !type.IsEnum) return true;
            var names = Enum.GetNames(type);
            var hit = names.FirstOrDefault(n => string.Equals(n, s.Trim(), StringComparison.OrdinalIgnoreCase));
            if (hit == null)
            {
                var guess = StringSuggest.Closest(s, names);
                error = $"'{s}' is not a {enumTypeName}" + (guess != null ? $" (did you mean '{guess}'?)" : "") + $"; values: {string.Join(", ", names)}.";
                return false;
            }
            converted = Convert.ToInt64(Enum.Parse(type, hit));
            return true;
        }

        /// <summary>Integer value → enum name (or the raw value when it is not a declared member).</summary>
        public static object EnumName(string enumTypeName, int value)
        {
            var type = typeof(ParticleSystem).Assembly.GetType("UnityEngine." + enumTypeName) ?? typeof(Renderer).Assembly.GetType("UnityEngine." + enumTypeName);
            if (type == null || !type.IsEnum) return value;
            var name = Enum.GetName(type, Enum.ToObject(type, value));
            return name ?? (object)value;
        }

        // ── Reading ───────────────────────────────────────────────────

        /// <summary>Compact {friendly: value} of one module (enabled first).</summary>
        public static Dictionary<string, object> Read(SerializedObject so, ParticleModuleInfo m)
        {
            var result = new Dictionary<string, object>();
            // get shows the runtime-API name only where it differs meaningfully from the
            // serialized one (duration, loop, simulationSpace, maxParticles, shapeType …);
            // input aliases such as startSizeX → startSize stay input-only.
            var reverse = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var kv in m.Aliases)
                if ((kv.Value.StartsWith("/", StringComparison.Ordinal) || DisplayAliases.Contains(m.Name + "." + kv.Key)) && !reverse.ContainsKey(kv.Value))
                    reverse[kv.Value] = kv.Key;

            if (m.HasEnabled)
            {
                var en = so.FindProperty(m.Prefix + ".enabled");
                if (en != null) result["enabled"] = en.boolValue;
            }

            IEnumerable<string> rels;
            if (m.IsRenderer) rels = RendererFields;
            else
            {
                var list = new List<string>();
                if (m.Name == "main") list.AddRange(m.TopLevel.Select(t => "/" + t));
                list.AddRange(ChildNames(so, m).Where(n => !m.TopLevel.Contains(n) || so.FindProperty(m.Prefix + "." + n) != null));
                rels = list;
            }

            foreach (var rel in rels)
            {
                if (rel == "enabled" || rel == "serializedVersion") continue;
                var prop = so.FindProperty(Absolute(m, rel));
                if (prop == null) continue;
                var bare = rel.TrimStart('/');
                var name = reverse.TryGetValue(rel, out var alias) ? alias : Friendly(bare);
                if (m.Name == "emission" && (bare == "m_Bursts" || bare == "m_BurstCount")) continue;
                if (m.IsRenderer && bare == "m_Materials")
                {
                    var mats = new List<object>();
                    for (var i = 0; i < prop.arraySize; i++)
                    {
                        var mat = prop.GetArrayElementAtIndex(i).objectReferenceValue;
                        mats.Add(mat == null ? null : (object)Describe(mat));
                    }
                    result["material"] = mats.Count > 0 ? mats[0] : null;
                    if (mats.Count > 1) result["trailMaterial"] = mats[1];
                    continue;
                }
                object value;
                if (m.Enums.TryGetValue(rel, out var enumType) && prop.propertyType == SerializedPropertyType.Integer)
                    value = EnumName(enumType, prop.intValue);
                else
                    value = SerializedEdit.Snapshot(prop);
                result[name] = value;
            }
            return result;
        }

        private static readonly HashSet<string> DisplayAliases = new HashSet<string>(StringComparer.Ordinal)
        {
            "main.maxParticles", "main.startSize3D", "main.startRotation3D", "main.flipRotation",
            "shape.shapeType", "shape.meshShapeType",
            "limitVelocityOverLifetime.limit", "limitVelocityOverLifetime.separateAxes",
            "colorOverLifetime.color", "colorBySpeed.color", "sizeOverLifetime.size", "sizeBySpeed.size",
            "rotationOverLifetime.z", "rotationBySpeed.z", "collision.mode", "collision.lifetimeLoss", "externalForces.multiplier"
        };

        private static readonly string[] RendererFields =
        {
            "m_Enabled", "m_RenderMode", "m_Materials", "m_RenderAlignment", "m_SortMode", "m_SortingFudge", "m_MinParticleSize", "m_MaxParticleSize",
            "m_LengthScale", "m_VelocityScale", "m_CameraVelocityScale", "m_Pivot", "m_Flip", "m_AllowRoll", "m_Mesh",
            "m_CastShadows", "m_ReceiveShadows", "m_SortingOrder", "m_MaskInteraction"
        };

        private static Dictionary<string, object> Describe(UnityEngine.Object o)
        {
            var d = new Dictionary<string, object> { { "name", o.name } };
            var path = AssetDatabase.GetAssetPath(o);
            if (!string.IsNullOrEmpty(path)) d["assetPath"] = path;
            if (o is Material mat && mat.shader != null) d["shader"] = mat.shader.name;
            return d;
        }

        // ── Bursts (runtime API: the serialized array has a separate count field) ──

        public static List<object> ReadBursts(ParticleSystem ps)
        {
            var e = ps.emission;
            var bursts = new ParticleSystem.Burst[e.burstCount];
            e.GetBursts(bursts);
            return bursts.Select(b => (object)new Dictionary<string, object>
            {
                { "time", CurveValues.R(b.time) },
                { "count", MinMaxCurveToJson(b.count) },
                { "cycles", b.cycleCount },
                { "interval", CurveValues.R(b.repeatInterval) },
                { "probability", CurveValues.R(b.probability) }
            }).ToList();
        }

        private static object MinMaxCurveToJson(ParticleSystem.MinMaxCurve c)
        {
            switch (c.mode)
            {
                case ParticleSystemCurveMode.Constant: return CurveValues.R(c.constant);
                case ParticleSystemCurveMode.TwoConstants: return new Dictionary<string, object> { { "min", CurveValues.R(c.constantMin) }, { "max", CurveValues.R(c.constantMax) } };
                default: return new Dictionary<string, object> { { "curve", CurveValues.CurveToJson(c.curve) }, { "multiplier", CurveValues.R(c.curveMultiplier) } };
            }
        }

        /// <summary>[{time, count, cycles, interval, probability}] → bursts. count: number or [min,max] / {min,max}.</summary>
        public static bool TryParseBursts(object raw, out ParticleSystem.Burst[] bursts, out string error)
        {
            bursts = null;
            error = null;
            if (!(raw is List<object> list))
            {
                error = "bursts expects a list of {time, count, cycles, interval, probability} (count: number or [min,max]).";
                return false;
            }
            var result = new List<ParticleSystem.Burst>();
            for (var i = 0; i < list.Count; i++)
            {
                if (!(list[i] is Dictionary<string, object> d))
                {
                    error = $"bursts[{i}] must be an object {{time, count, cycles, interval, probability}}.";
                    return false;
                }
                float time = 0f, interval = 0.01f, probability = 1f;
                int cycles = 1;
                ParticleSystem.MinMaxCurve count = 30f;
                foreach (var kv in d)
                {
                    switch (kv.Key.ToLowerInvariant())
                    {
                        case "time": if (!F(kv.Value, out time)) return Bad(i, kv.Key, out error); break;
                        case "interval": case "repeatinterval": if (!F(kv.Value, out interval)) return Bad(i, kv.Key, out error); break;
                        case "probability": if (!F(kv.Value, out probability)) return Bad(i, kv.Key, out error); break;
                        case "cycles": case "cyclecount":
                            if (!SerializedEdit.TryLong(kv.Value, out var c)) return Bad(i, kv.Key, out error);
                            cycles = (int)c;
                            break;
                        case "count":
                            if (SerializedEdit.TryDouble(kv.Value, out var n)) count = (float)n;
                            else if (kv.Value is List<object> mm && mm.Count == 2 && F(mm[0], out var a) && F(mm[1], out var b)) count = new ParticleSystem.MinMaxCurve(a, b);
                            else if (kv.Value is Dictionary<string, object> md && md.TryGetValue("min", out var mn) && md.TryGetValue("max", out var mx) && F(mn, out var a2) && F(mx, out var b2)) count = new ParticleSystem.MinMaxCurve(a2, b2);
                            else return Bad(i, kv.Key, out error);
                            break;
                        default:
                            var guess = StringSuggest.Closest(kv.Key, new[] { "time", "count", "cycles", "interval", "probability" });
                            error = $"bursts[{i}]: unknown field '{kv.Key}'" + (guess != null ? $" (did you mean '{guess}'?)" : "") + ".";
                            return false;
                    }
                }
                result.Add(new ParticleSystem.Burst(time, count, cycles, Mathf.Max(0.0001f, interval)) { probability = Mathf.Clamp01(probability) });
            }
            bursts = result.ToArray();
            return true;
        }

        private static bool F(object v, out float f)
        {
            f = 0f;
            if (!SerializedEdit.TryDouble(v, out var d)) return false;
            f = (float)d;
            return true;
        }

        private static bool Bad(int i, string key, out string error)
        {
            error = $"bursts[{i}].{key} has an invalid value (numbers; count may be [min,max]).";
            return false;
        }
    }
}

#endif
