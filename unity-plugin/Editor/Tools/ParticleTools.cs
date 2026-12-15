// ParticleTools — manage_particles: built-in ParticleSystem authoring
// (presets, every module by friendly name through SerializedEdit + CurveValues,
// edit-mode playback / deterministic simulate for capture) plus LineRenderer
// and TrailRenderer authoring. One Ctrl+Z step per mutating call.
//
// ParticleSystem code is compiled only with com.unity.modules.particlesystem
// (UNITY_MCP_HAS_PARTICLESYSTEM); line/trail actions need no module.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Linq;

using UnityEditor;

using UnityEngine;

namespace UnityMCP
{
    internal static class ParticleTools
    {
        internal static readonly string[] ParticleActions = { "create", "get", "set", "play", "stop", "pause", "restart", "simulate", "list_presets" };
        internal static readonly string[] LineActions = { "create_line", "set_line", "add_trail" };
        internal static readonly string[] Presets = { "fire", "smoke", "sparks", "rain", "snow", "dust", "explosion", "magic", "blank" };

        [MCPTool("manage_particles", Tags = new[] { "effects" },
            Description = "Built-in ParticleSystem + LineRenderer/TrailRenderer authoring. Actions: create (presets fire|smoke|sparks|rain|snow|dust|explosion|magic|blank, with the pipeline's particle material), get, set (module values by friendly or serialized name, did-you-mean), " +
            "play/stop/pause/restart, simulate (deterministic, also in edit mode), list_presets, create_line, set_line, add_trail. Particle rotations are in RADIANS, shape-module angles in DEGREES. create/set/create_line/set_line/add_trail support dryRun.",
            Details = "create {preset fire|smoke|sparks|rain|snow|dust|explosion|magic|blank, name, parent, position, rotation, properties, material}: a ready multi-module system with the pipeline's particle material (URP Particles/Unlit, Built-in Particles/Standard Unlit; additive presets reuse one material created under the authoring root). " +
            "get {target, module?, verbose?}: playback state (particleCount, time) + every module's enabled flag and, for enabled modules, compact values. " +
            "set {target, module, properties} or {target, properties:{\"emission.rateOverTime\":20, shape:{radius:2}}}: write module values by friendly name (runtime-API names: startLifetime, maxParticles, simulationSpace, shapeType, radius, rateOverTime, bursts, color, size, renderMode, material …; exact serialized paths also work), did-you-mean on module/property names, enum values by name, particle rotations (startRotation, rotationOverLifetime, rotationBySpeed) in RADIANS as Unity stores them, but shape-module angles (shape.angle, shape.arc, shape.rotation) in DEGREES. Setting a disabled module's values enables it unless enabled:false is passed. " +
            "MinMaxCurve values: 5 (constant) · [2,5] (random between two constants) · {curve:[[0,1],[1,0]], multiplier:2} · {curveMin, curveMax} · preset names (fadeOut, easeInOut, bell, linear …). MinMaxGradient: \"#FF8800\" · [colorA, colorB] (random between) · {gradient:[[0,\"#FFF\"],[1,\"#F000\"]]} · {gradientMin, gradientMax} · {randomColor: gradient}. " +
            "play/stop/pause/restart {target, withChildren}; simulate {target, time, restart}: deterministic ParticleSystem.Simulate (works in edit mode) — follow with camera_capture to see the state. " +
            "create_line {points, width, color, material, loop, worldSpace}, set_line {target, …same, properties}, add_trail {target, time, width, color, material, minVertexDistance}: width = number | [start,end] | curve; color = color | [start,end] | gradient.")]
        [MCPParam("action", Required = true, EnumValues = new[] { "create", "get", "set", "play", "stop", "pause", "restart", "simulate", "list_presets", "create_line", "set_line", "add_trail" }, Description = "Action to perform.")]
        [MCPParam("target", Description = "get/set/play/stop/pause/restart/simulate/set_line/add_trail: the GameObject with the ParticleSystem / LineRenderer / TrailRenderer (hierarchy path, globalId, instanceId or name).")]
        [MCPParam("preset", EnumValues = new[] { "fire", "smoke", "sparks", "rain", "snow", "dust", "explosion", "magic", "blank" }, Description = "create: starting setup (default blank). list_presets describes them.")]
        [MCPParam("name", Description = "create/create_line: GameObject name (default: the preset / 'Line').")]
        [MCPParam("parent", Description = "create/create_line: parent object handle.")]
        [MCPParam("position", Type = "array", ItemType = "number", Description = "create/create_line: position [x,y,z] (local when parented).")]
        [MCPParam("rotation", Type = "array", ItemType = "number", Description = "create/create_line: Euler rotation [x,y,z].")]
        [MCPParam("module", Description = "set/get: module name — main, emission, shape, velocityOverLifetime, limitVelocityOverLifetime, inheritVelocity, lifetimeByEmitterSpeed, forceOverLifetime, colorOverLifetime, colorBySpeed, sizeOverLifetime, sizeBySpeed, rotationOverLifetime, rotationBySpeed, externalForces, noise, collision, trigger, subEmitters, textureSheetAnimation, lights, trails, customData, renderer.")]
        [MCPParam("properties", Type = "object", Description = "set: {property: value} within `module`, or {\"module.property\": value} / {module: {property: value}} without it. create: overrides applied after the preset (same forms). set_line/add_trail: extra serialized LineRenderer/TrailRenderer properties (e.g. numCornerVertices, alignment, textureMode).")]
        [MCPParam("material", Description = "create/create_line/set_line/add_trail: material handle (asset path / guid / name). Default: the pipeline's particle material. set: use module:'renderer', properties:{material: …}.")]
        [MCPParam("time", Type = "number", Description = "simulate: seconds to simulate (default 1). add_trail: trail lifetime in seconds (default 0.5).")]
        [MCPParam("restart", Type = "boolean", Description = "simulate: restart from t=0 first (default true); false advances from the current state.")]
        [MCPParam("withChildren", Type = "boolean", Description = "play/stop/pause/restart/simulate: include child particle systems (default true).")]
        [MCPParam("clear", Type = "boolean", Description = "stop: also remove live particles (default true; false = stop emitting and let them die).")]
        [MCPParam("points", Type = "array", Description = "create_line/set_line: positions [[x,y,z], …] (world space unless worldSpace:false).")]
        [MCPParam("width", JsonSchema = @"{""type"":[""number"",""array"",""object"",""string""],""description"":""create_line/set_line/add_trail: number, [start, end], a curve preset name, or a curve ({curve:[[t,w],…], multiplier} / key list).""}")]
        [MCPParam("color", JsonSchema = @"{""type"":[""string"",""array"",""object""],""description"":""create_line/set_line/add_trail: a color ('#RRGGBB(AA)'), [startColor, endColor], or a gradient ({colorKeys, alphaKeys} / stop list).""}")]
        [MCPParam("loop", Type = "boolean", Description = "create_line/set_line: connect the last point to the first.")]
        [MCPParam("worldSpace", Type = "boolean", Description = "create_line/set_line: points are in world space (default true).")]
        [MCPParam("minVertexDistance", Type = "number", Description = "add_trail: minimum distance between trail points (default 0.1).")]
        [MCPParam("verbose", Type = "boolean", Description = "get: include the values of disabled modules too.")]
        [MCPParam("dryRun", Type = "boolean", Description = "create/set/create_line/set_line/add_trail: validate and report without changing anything.")]
        internal static object ManageParticles(Dictionary<string, object> args)
        {
            if (ToolRegistry.RequireObjectArgs(args, "properties") is Dictionary<string, object> notAnObject) return notAnObject;
            var action = ToolRegistry.GetString(args, "action");
            try
            {
                switch (action)
                {
                    case "create_line": return CreateLine(args);
                    case "set_line": return SetLine(args);
                    case "add_trail": return AddTrail(args);
                    case "list_presets": return ListPresets();
                }
#if UNITY_MCP_HAS_PARTICLESYSTEM
                switch (action)
                {
                    case "create": return Create(args);
                    case "get": return Get(args);
                    case "set": return Set(args);
                    case "play":
                    case "stop":
                    case "pause":
                    case "restart":
                    case "simulate":
                        return Playback(action, args);
                }
#else
                if (ParticleActions.Contains(action))
                    return ToolError.NotSupported("The Particle System module (com.unity.modules.particlesystem) is disabled in this project.",
                        "Enable it in Package Manager > Built-in, or call manage_packages add com.unity.modules.particlesystem.");
#endif
                return EffectsCommon.UnknownChoice("action", action, ParticleActions.Concat(LineActions));
            }
            catch (Exception ex)
            {
                return ToolError.Make(ToolErrorCodes.ToolException, $"manage_particles {action} failed: {ex.Message}");
            }
        }

        // ── Presets ───────────────────────────────────────────────────

        private static readonly Dictionary<string, string> PresetNotes = new Dictionary<string, string>
        {
            { "fire", "looping flames: cone upward, warm gradient fading out, noise flicker; additive" },
            { "smoke", "slow rising grey puffs growing and fading, random rotation; alpha blended" },
            { "sparks", "fast stretched embers with gravity, bursts every 0.6 s; additive" },
            { "rain", "streaks falling from a 20x20 box; default position y=10; alpha blended" },
            { "snow", "drifting flakes falling from a 20x20 box with noise; default position y=10; alpha blended" },
            { "dust", "sparse floating motes in a 3 m sphere, fading in and out; alpha blended" },
            { "explosion", "one-shot burst of 80 fireballs expanding and darkening (loop off, plays on awake); additive" },
            { "magic", "orbiting sparkles with random cyan→magenta colors; additive" },
            { "blank", "Unity's default particle system with the pipeline particle material" }
        };

        private static object ListPresets() => new Dictionary<string, object>
        {
            { "presets", Presets.Select(p => (object)new Dictionary<string, object> { { "name", p }, { "description", PresetNotes[p] } }).ToList() },
            { "note", "create {preset} then set {module, properties} to tune; values use the same forms get returns." }
        };

        private static Dictionary<string, object> P(params (string key, object value)[] e)
        {
            var d = new Dictionary<string, object>();
            foreach (var (k, v) in e) d[k] = v;
            return d;
        }

        private static List<object> L(params object[] items) => new List<object>(items);

        /// <summary>Preset → {module.property: value} and whether it wants additive blending.</summary>
        internal static Dictionary<string, object> PresetProperties(string preset, out bool additive, out Vector3? defaultPosition)
        {
            additive = false;
            defaultPosition = null;
            var upCone = L(-90.0, 0.0, 0.0);
            switch (preset)
            {
                case "fire":
                    additive = true;
                    return P(
                        ("main.duration", 2.0), ("main.loop", true), ("main.startLifetime", L(0.6, 1.2)), ("main.startSpeed", L(0.6, 1.6)),
                        ("main.startSize", L(0.35, 0.8)), ("main.startColor", L("#FFC24A", "#FF6A1F")), ("main.startRotation", L(0.0, 6.283)),
                        ("main.gravityModifier", -0.05), ("main.simulationSpace", "World"), ("main.maxParticles", 400L),
                        ("emission.rateOverTime", 45.0),
                        ("shape.shapeType", "Cone"), ("shape.angle", 12.0), ("shape.radius", 0.25), ("shape.rotation", upCone),
                        ("colorOverLifetime.color", P(("gradient", P(("colorKeys", L(L(0.0, "#FFE8A0"), L(0.35, "#FF8A2A"), L(1.0, "#A0240A"))), ("alphaKeys", L(L(0.0, 0.0), L(0.12, 1.0), L(0.7, 0.6), L(1.0, 0.0))))))),
                        ("sizeOverLifetime.size", P(("curve", L(L(0.0, 0.6), L(0.35, 1.0), L(1.0, 0.15))))),
                        ("noise.strength", 0.35), ("noise.frequency", 1.4), ("noise.scrollSpeed", 0.8), ("noise.quality", "Medium"));
                case "smoke":
                    return P(
                        ("main.duration", 4.0), ("main.loop", true), ("main.startLifetime", L(2.5, 4.0)), ("main.startSpeed", L(0.4, 0.9)),
                        ("main.startSize", L(0.8, 1.5)), ("main.startColor", L("#4F4F4FC0", "#8A8A8AC0")), ("main.startRotation", L(0.0, 6.283)),
                        ("main.simulationSpace", "World"), ("main.maxParticles", 200L),
                        ("emission.rateOverTime", 12.0),
                        ("shape.shapeType", "Cone"), ("shape.angle", 18.0), ("shape.radius", 0.4), ("shape.rotation", upCone),
                        ("colorOverLifetime.color", P(("gradient", P(("colorKeys", L(L(0.0, "#FFFFFF"), L(1.0, "#BBBBBB"))), ("alphaKeys", L(L(0.0, 0.0), L(0.2, 0.7), L(1.0, 0.0))))))),
                        ("sizeOverLifetime.size", P(("curve", L(L(0.0, 0.4), L(1.0, 1.0))), ("multiplier", 1.8))),
                        ("rotationOverLifetime.angularVelocity", L(-0.6, 0.6)),
                        ("forceOverLifetime.y", 0.15), ("forceOverLifetime.space", true),
                        ("noise.strength", 0.4), ("noise.frequency", 0.5), ("noise.scrollSpeed", 0.3));
                case "sparks":
                    additive = true;
                    return P(
                        ("main.duration", 1.0), ("main.loop", true), ("main.startLifetime", L(0.4, 0.9)), ("main.startSpeed", L(4.0, 8.0)),
                        ("main.startSize", L(0.03, 0.07)), ("main.startColor", L("#FFE7A8", "#FFB347")), ("main.gravityModifier", 1.0),
                        ("main.simulationSpace", "World"), ("main.maxParticles", 500L),
                        ("emission.rateOverTime", 20.0), ("emission.bursts", L(P(("time", 0.0), ("count", L(15.0, 30.0)), ("cycles", 0L), ("interval", 0.6)))),
                        ("shape.shapeType", "Cone"), ("shape.angle", 35.0), ("shape.radius", 0.05), ("shape.rotation", upCone),
                        ("colorOverLifetime.color", P(("gradient", P(("colorKeys", L(L(0.0, "#FFFFFF"), L(0.3, "#FFC04A"), L(1.0, "#FF4A10"))), ("alphaKeys", L(L(0.0, 1.0), L(0.8, 1.0), L(1.0, 0.0))))))),
                        ("renderer.renderMode", "Stretch"), ("renderer.velocityScale", 0.04), ("renderer.lengthScale", 1.5));
                case "rain":
                    defaultPosition = new Vector3(0f, 10f, 0f);
                    return P(
                        ("main.duration", 1.0), ("main.loop", true), ("main.prewarm", true), ("main.startLifetime", 1.2), ("main.startSpeed", 0.0),
                        ("main.startSize", L(0.03, 0.05)), ("main.startColor", "#B8CCFF99"), ("main.simulationSpace", "World"), ("main.maxParticles", 3000L),
                        ("emission.rateOverTime", 900.0),
                        ("shape.shapeType", "Box"), ("shape.scale", L(20.0, 20.0, 0.1)), ("shape.rotation", L(90.0, 0.0, 0.0)),
                        ("velocityOverLifetime.y", -14.0), ("velocityOverLifetime.space", true),
                        ("renderer.renderMode", "Stretch"), ("renderer.velocityScale", 0.06), ("renderer.lengthScale", 1.0));
                case "snow":
                    defaultPosition = new Vector3(0f, 10f, 0f);
                    return P(
                        ("main.duration", 5.0), ("main.loop", true), ("main.prewarm", true), ("main.startLifetime", 9.0), ("main.startSpeed", 0.0),
                        ("main.startSize", L(0.05, 0.12)), ("main.startColor", "#FFFFFFE6"), ("main.startRotation", L(0.0, 6.283)),
                        ("main.simulationSpace", "World"), ("main.maxParticles", 2000L),
                        ("emission.rateOverTime", 150.0),
                        ("shape.shapeType", "Box"), ("shape.scale", L(20.0, 20.0, 0.1)), ("shape.rotation", L(90.0, 0.0, 0.0)),
                        ("velocityOverLifetime.y", -1.2), ("velocityOverLifetime.space", true),
                        ("noise.strength", 0.35), ("noise.frequency", 0.3), ("noise.scrollSpeed", 0.2));
                case "dust":
                    return P(
                        ("main.duration", 5.0), ("main.loop", true), ("main.prewarm", true), ("main.startLifetime", L(4.0, 8.0)), ("main.startSpeed", L(0.02, 0.1)),
                        ("main.startSize", L(0.02, 0.06)), ("main.startColor", "#E8D7B0"), ("main.maxParticles", 200L),
                        ("emission.rateOverTime", 20.0),
                        ("shape.shapeType", "Sphere"), ("shape.radius", 3.0),
                        ("colorOverLifetime.color", P(("gradient", P(("colorKeys", L(L(0.0, "#FFFFFF"), L(1.0, "#FFFFFF"))), ("alphaKeys", L(L(0.0, 0.0), L(0.5, 0.5), L(1.0, 0.0))))))),
                        ("noise.strength", 0.15), ("noise.frequency", 0.2), ("noise.scrollSpeed", 0.1));
                case "explosion":
                    additive = true;
                    return P(
                        ("main.duration", 1.0), ("main.loop", false), ("main.startLifetime", L(0.5, 1.2)), ("main.startSpeed", L(3.0, 9.0)),
                        ("main.startSize", L(0.5, 1.3)), ("main.startColor", L("#FFD27A", "#FF7A2A")), ("main.startRotation", L(0.0, 6.283)),
                        ("main.gravityModifier", -0.1), ("main.simulationSpace", "World"), ("main.maxParticles", 200L),
                        ("emission.rateOverTime", 0.0), ("emission.bursts", L(P(("time", 0.0), ("count", 80.0)))),
                        ("shape.shapeType", "Sphere"), ("shape.radius", 0.3),
                        ("limitVelocityOverLifetime.limit", 1.5), ("limitVelocityOverLifetime.dampen", 0.15),
                        ("colorOverLifetime.color", P(("gradient", P(("colorKeys", L(L(0.0, "#FFF6D0"), L(0.25, "#FF9A2A"), L(0.6, "#7A2A10"), L(1.0, "#202020"))), ("alphaKeys", L(L(0.0, 1.0), L(0.6, 0.8), L(1.0, 0.0))))))),
                        ("sizeOverLifetime.size", P(("curve", L(L(0.0, 0.3), L(0.2, 1.0), L(1.0, 1.4))))));
                case "magic":
                    additive = true;
                    return P(
                        ("main.duration", 2.0), ("main.loop", true), ("main.startLifetime", L(1.0, 2.0)), ("main.startSpeed", L(0.1, 0.4)),
                        ("main.startSize", L(0.05, 0.15)),
                        ("main.startColor", P(("randomColor", P(("colorKeys", L(L(0.0, "#4AF2FF"), L(0.5, "#8A6BFF"), L(1.0, "#FF5AE6"))))))),
                        ("main.simulationSpace", "World"), ("main.maxParticles", 300L),
                        ("emission.rateOverTime", 35.0),
                        ("shape.shapeType", "Sphere"), ("shape.radius", 0.6),
                        ("velocityOverLifetime.orbitalY", 1.6), ("velocityOverLifetime.y", 0.3),
                        ("colorOverLifetime.color", P(("gradient", P(("colorKeys", L(L(0.0, "#FFFFFF"), L(1.0, "#FFFFFF"))), ("alphaKeys", L(L(0.0, 0.0), L(0.2, 1.0), L(1.0, 0.0))))))),
                        ("sizeOverLifetime.size", "bell"),
                        ("noise.strength", 0.3), ("noise.frequency", 0.8));
                default:
                    return new Dictionary<string, object>();
            }
        }

#if UNITY_MCP_HAS_PARTICLESYSTEM

        // ── create ────────────────────────────────────────────────────

        private static object Create(Dictionary<string, object> args)
        {
            var preset = ToolRegistry.GetString(args, "preset", "blank");
            if (string.IsNullOrEmpty(preset)) preset = "blank";
            preset = preset.Trim().ToLowerInvariant();
            if (!Presets.Contains(preset)) return EffectsCommon.UnknownChoice("preset", preset, Presets);

            var presetProps = PresetProperties(preset, out var additive, out var defaultPosition);
            var overrides = args.TryGetValue("properties", out var rawProps) ? rawProps as Dictionary<string, object> : null;
            if (rawProps != null && overrides == null) return ToolError.InvalidArgs("properties must be an object.");

            Material explicitMat = null;
            if (args.TryGetValue("material", out var matRaw) && matRaw != null && !(matRaw is string ms && ms.Length == 0))
            {
                explicitMat = EffectMaterials.Resolve(matRaw, out var matError);
                if (explicitMat == null) return matError;
            }

            var dryRun = MutationGate.IsDryRun(args);
            var defaultName = char.ToUpperInvariant(preset[0]) + preset.Substring(1);
            if (preset == "blank") defaultName = "Particle System";

            using (var scope = new AuthoringUndoScope("MCP create particles " + preset))
            {
                var go = EffectsCommon.CreateObject(args, defaultName, defaultPosition, out var createError);
                if (go == null) return createError;
                var ps = Undo.AddComponent<ParticleSystem>(go);
                var renderer = go.GetComponent<ParticleSystemRenderer>();

                var changes = new List<object>();
                var problems = new List<object>();
                var psSo = new SerializedObject(ps);
                var rSo = new SerializedObject(renderer);
                var pending = new PendingRuntime();
                if (!CollectAndApply(ps, psSo, rSo, null, presetProps, changes, problems, pending, autoEnable: true) ||
                    (overrides != null && !CollectAndApply(ps, psSo, rSo, null, overrides, changes, problems, pending, autoEnable: true)))
                {
                    scope.Revert();
                    return PropertyError("create " + preset, problems);
                }

                string createdMaterial = null;
                Material material = explicitMat;
                if (material == null && pending.Material == null)
                {
                    if (dryRun) material = null;
                    else
                    {
                        material = EffectMaterials.Get(additive ? "additive" : "alpha", out createdMaterial, out var matErr);
                        if (material == null && matErr != null) Debug.LogWarning("[UnityMCP] " + matErr);
                    }
                }

                if (dryRun)
                {
                    var goName = go.name;
                    scope.Revert();
                    return new Dictionary<string, object>
                    {
                        { "dryRun", true },
                        { "action", "create" },
                        { "would", $"create a '{preset}' particle system named '{goName}' with {changes.Count} module value(s)" + (explicitMat == null && additive ? " and the shared additive particle material (created under the authoring root if missing)" : "") },
                        { "preset", preset },
                        { "changes", changes },
                        { "note", "Nothing was changed. Re-run without dryRun to apply." }
                    };
                }

                psSo.ApplyModifiedPropertiesWithoutUndo();
                if (material != null && pending.Material == null) pending.Material = material;
                ApplyRendererMaterials(rSo, pending);
                rSo.ApplyModifiedPropertiesWithoutUndo();
                if (pending.Bursts != null) { var e = ps.emission; e.SetBursts(pending.Bursts); }

                ps.Clear(true);
                ps.Simulate(0f, true, true);
                if (ps.main.playOnAwake) ps.Play(true);
                Selection.activeGameObject = go;

                var result = new Dictionary<string, object>
                {
                    { "created", true },
                    { "preset", preset },
                    { "object", ObjectRefResolver.Describe(go) },
                    { "material", renderer.sharedMaterial != null ? (object)MaterialInfo(renderer.sharedMaterial) : null },
                    { "pipeline", EffectMaterials.Pipeline() },
                    { "enabledModules", EnabledModules(psSo, rSo) },
                    { "changeCount", changes.Count },
                    { "hint", "simulate {target, time} then camera_capture to see it; get lists every module value." }
                };
                if (createdMaterial != null) result["createdAssets"] = new List<object> { createdMaterial };
                return result;
            }
        }

        private static Dictionary<string, object> MaterialInfo(Material m)
        {
            var d = new Dictionary<string, object> { { "name", m.name }, { "shader", m.shader != null ? m.shader.name : null } };
            var p = AssetDatabase.GetAssetPath(m);
            if (!string.IsNullOrEmpty(p)) d["assetPath"] = p;
            return d;
        }

        private static List<object> EnabledModules(SerializedObject psSo, SerializedObject rSo)
        {
            psSo.Update();
            var list = new List<object>();
            foreach (var m in ParticleModules.All)
            {
                if (m.IsRenderer || !m.HasEnabled) continue;
                var en = psSo.FindProperty(m.Prefix + ".enabled");
                if (en != null && en.boolValue) list.Add(m.Name);
            }
            return list;
        }

        // ── set ───────────────────────────────────────────────────────

        private sealed class PendingRuntime
        {
            public ParticleSystem.Burst[] Bursts;
            public Material Material;
            public Material TrailMaterial;
            public bool MaterialSet;
            public bool TrailMaterialSet;
        }

        private static object Set(Dictionary<string, object> args)
        {
            var ps = EffectsCommon.ResolveComponent<ParticleSystem>(args, "target", "Add one with manage_particles create, or target the GameObject that has the ParticleSystem.", out var err);
            if (ps == null) return err;
            var moduleName = ToolRegistry.GetString(args, "module");
            ParticleModuleInfo module = null;
            if (!string.IsNullOrEmpty(moduleName))
            {
                module = ParticleModules.Find(moduleName);
                if (module == null) return ParticleModules.UnknownModule(moduleName);
            }
            var properties = args.TryGetValue("properties", out var raw) ? raw as Dictionary<string, object> : null;
            if (properties == null || properties.Count == 0)
                return ToolError.InvalidArgs("properties is required: {property: value} with module, or {\"module.property\": value} without it.");

            var renderer = ps.GetComponent<ParticleSystemRenderer>();
            var psSo = new SerializedObject(ps);
            var rSo = new SerializedObject(renderer);
            var changes = new List<object>();
            var problems = new List<object>();
            var pending = new PendingRuntime();
            if (!CollectAndApply(ps, psSo, rSo, module, properties, changes, problems, pending, autoEnable: true))
                return PropertyError($"set on '{ps.name}'", problems);
            ApplyRendererMaterials(rSo, pending, changes);

            if (MutationGate.IsDryRun(args))
            {
                return new Dictionary<string, object>
                {
                    { "dryRun", true },
                    { "action", "set" },
                    { "would", $"set {changes.Count} particle value(s) on '{ps.name}'" },
                    { "changes", changes },
                    { "object", ObjectRefResolver.Describe(ps.gameObject) },
                    { "note", "Nothing was changed. Re-run without dryRun to apply." }
                };
            }

            using (new AuthoringUndoScope($"MCP set particles {ps.name}"))
            {
                psSo.ApplyModifiedProperties();
                rSo.ApplyModifiedProperties();
                if (pending.Bursts != null)
                {
                    Undo.RecordObject(ps, "MCP set bursts");
                    var e = ps.emission;
                    e.SetBursts(pending.Bursts);
                }
            }
            if (!Application.isPlaying && ps.isPlaying)
            {
                // Edit-mode preview: restart so the new values are visible immediately.
                ps.Simulate(0f, true, true);
                ps.Play(true);
            }
            return new Dictionary<string, object>
            {
                { "set", true },
                { "changes", changes },
                { "object", ObjectRefResolver.Describe(ps.gameObject) }
            };
        }

        private static Dictionary<string, object> PropertyError(string what, List<object> problems) =>
            ToolError.Make(ToolErrorCodes.InvalidArgs,
                $"{what}: nothing was changed — " + SerializedEdit.Summarize(problems),
                "Fix the listed propertyProblems (manage_particles get shows module names and current values) and retry.", false,
                new Dictionary<string, object> { { "propertyProblems", problems } });

        /// <summary>
        /// Expand {module: {…}} / {"module.prop": v} / (module given) {prop: v} and write each
        /// value into psSo / rSo (not applied). Bursts and materials are collected in
        /// <paramref name="pending"/>. Returns false when any problem was recorded.
        /// </summary>
        private static bool CollectAndApply(ParticleSystem ps, SerializedObject psSo, SerializedObject rSo, ParticleModuleInfo module,
            Dictionary<string, object> properties, List<object> changes, List<object> problems, PendingRuntime pending, bool autoEnable)
        {
            var entries = new List<(ParticleModuleInfo m, string key, object value)>();
            foreach (var kv in properties)
            {
                if (module != null)
                {
                    entries.Add((module, kv.Key, kv.Value));
                    continue;
                }
                var asModule = ParticleModules.Find(kv.Key);
                if (asModule != null && kv.Value is Dictionary<string, object> nested)
                {
                    foreach (var inner in nested) entries.Add((asModule, inner.Key, inner.Value));
                    continue;
                }
                var dot = kv.Key.IndexOf('.');
                var head = dot < 0 ? kv.Key : kv.Key.Substring(0, dot);
                var m = ParticleModules.Find(head);
                if (m == null || dot < 0)
                {
                    var guess = StringSuggest.Closest(head, ParticleModules.Names);
                    problems.Add(new Dictionary<string, object>
                    {
                        { "property", kv.Key },
                        { "error", dot < 0 && m != null
                            ? $"'{kv.Key}' is a module: pass {{\"{kv.Key}\": {{property: value}}}} or use module:\"{m.Name}\"."
                            : $"'{kv.Key}' does not start with a module name" + (guess != null ? $" — did you mean '{guess}.…'?" : "") + " (use \"module.property\", or pass module)." },
                        { "modules", ParticleModules.Names.Cast<object>().ToList() }
                    });
                    continue;
                }
                entries.Add((m, kv.Key.Substring(dot + 1), kv.Value));
            }

            var explicitEnabled = new HashSet<string>(entries.Where(e => string.Equals(e.key, "enabled", StringComparison.OrdinalIgnoreCase)).Select(e => e.m.Name));
            var touched = new HashSet<string>();
            foreach (var (m, key, value) in entries)
            {
                var so = m.IsRenderer ? rSo : psSo;
                if (string.Equals(key, "enabled", StringComparison.OrdinalIgnoreCase))
                {
                    var path = m.IsRenderer ? "m_Enabled" : m.HasEnabled ? m.Prefix + ".enabled" : null;
                    if (path == null)
                    {
                        problems.Add(new Dictionary<string, object> { { "module", m.Name }, { "property", key }, { "error", "the main module cannot be disabled." } });
                        continue;
                    }
                    Write(so, so.FindProperty(path), m, key, value, null, changes, problems);
                    continue;
                }
                if (m.Name == "emission" && string.Equals(key, "bursts", StringComparison.OrdinalIgnoreCase))
                {
                    if (!ParticleModules.TryParseBursts(value, out var bursts, out var be))
                        problems.Add(new Dictionary<string, object> { { "module", m.Name }, { "property", key }, { "error", be } });
                    else
                    {
                        pending.Bursts = bursts;
                        changes.Add(new Dictionary<string, object> { { "module", m.Name }, { "property", "bursts" }, { "before", ParticleModules.ReadBursts(ps) }, { "after", value } });
                        touched.Add(m.Name);
                    }
                    continue;
                }
                if (m.IsRenderer && (string.Equals(key, "material", StringComparison.OrdinalIgnoreCase) || string.Equals(key, "trailMaterial", StringComparison.OrdinalIgnoreCase)))
                {
                    Material mat = null;
                    if (value != null && !(value is string es && es.Length == 0))
                    {
                        mat = EffectMaterials.Resolve(value, out var me);
                        if (mat == null)
                        {
                            problems.Add(new Dictionary<string, object> { { "module", m.Name }, { "property", key }, { "error", me?["error"] } });
                            continue;
                        }
                    }
                    if (string.Equals(key, "material", StringComparison.OrdinalIgnoreCase)) { pending.Material = mat; pending.MaterialSet = true; }
                    else { pending.TrailMaterial = mat; pending.TrailMaterialSet = true; }
                    continue;
                }

                var prop = ParticleModules.Resolve(so, m, key, out var enumType, out var problem);
                if (prop == null) { problems.Add(problem); continue; }
                if (Write(so, prop, m, key, value, enumType, changes, problems)) touched.Add(m.Name);
            }

            if (autoEnable)
            {
                foreach (var name in touched)
                {
                    var m = ParticleModules.Find(name);
                    if (m == null || !m.HasEnabled || explicitEnabled.Contains(name)) continue;
                    var en = psSo.FindProperty(m.Prefix + ".enabled");
                    if (en != null && !en.boolValue)
                    {
                        en.boolValue = true;
                        changes.Add(new Dictionary<string, object> { { "module", m.Name }, { "property", "enabled" }, { "propertyPath", en.propertyPath }, { "before", false }, { "after", true }, { "auto", true } });
                    }
                }
            }
            return problems.Count == 0;
        }

        private static bool Write(SerializedObject so, SerializedProperty prop, ParticleModuleInfo m, string key, object value, string enumType,
            List<object> changes, List<object> problems)
        {
            if (prop == null)
            {
                problems.Add(new Dictionary<string, object> { { "module", m.Name }, { "property", key }, { "error", "property not found." } });
                return false;
            }
            var v = value;
            if (enumType != null && !ParticleModules.TryEnumValue(enumType, value, out v, out var enumError))
            {
                problems.Add(new Dictionary<string, object> { { "module", m.Name }, { "property", key }, { "propertyPath", prop.propertyPath }, { "error", enumError } });
                return false;
            }
            var before = enumType != null && prop.propertyType == SerializedPropertyType.Integer ? ParticleModules.EnumName(enumType, prop.intValue) : SerializedEdit.Snapshot(prop);
            if (!SerializedEdit.TryAssign(prop, v, out var error))
            {
                problems.Add(new Dictionary<string, object> { { "module", m.Name }, { "property", key }, { "propertyPath", prop.propertyPath }, { "propertyType", prop.type }, { "error", error } });
                return false;
            }
            var after = enumType != null && prop.propertyType == SerializedPropertyType.Integer ? ParticleModules.EnumName(enumType, prop.intValue) : SerializedEdit.Snapshot(prop);
            changes.Add(new Dictionary<string, object> { { "module", m.Name }, { "property", key }, { "propertyPath", prop.propertyPath }, { "before", before }, { "after", after } });
            return true;
        }

        private static void ApplyRendererMaterials(SerializedObject rSo, PendingRuntime pending, List<object> changes = null)
        {
            var mats = rSo.FindProperty("m_Materials");
            if (mats == null) return;
            void SetAt(int i, Material mat, string label)
            {
                if (mats.arraySize <= i) mats.arraySize = i + 1;
                var el = mats.GetArrayElementAtIndex(i);
                var before = el.objectReferenceValue != null ? el.objectReferenceValue.name : null;
                el.objectReferenceValue = mat;
                changes?.Add(new Dictionary<string, object> { { "module", "renderer" }, { "property", label }, { "propertyPath", el.propertyPath }, { "before", before }, { "after", mat != null ? mat.name : null } });
            }
            if (pending.Material != null || pending.MaterialSet) SetAt(0, pending.Material, "material");
            if (pending.TrailMaterial != null || pending.TrailMaterialSet) SetAt(1, pending.TrailMaterial, "trailMaterial");
        }

        // ── get ───────────────────────────────────────────────────────

        private static object Get(Dictionary<string, object> args)
        {
            var go = EffectsCommon.ResolveGameObject(args, "target", out var err);
            if (go == null) return err;
            var ps = go.GetComponent<ParticleSystem>();
            if (ps == null)
            {
                var lr = go.GetComponent<LineRenderer>();
                if (lr != null) return DescribeLine(lr);
                var tr = go.GetComponent<TrailRenderer>();
                if (tr != null) return DescribeTrail(tr);
                return ToolError.Make(ToolErrorCodes.ObjectNotFound, $"'{go.name}' has no ParticleSystem, LineRenderer or TrailRenderer.",
                    "Create one with manage_particles create / create_line / add_trail.", false);
            }
            var renderer = ps.GetComponent<ParticleSystemRenderer>();
            var psSo = new SerializedObject(ps);
            var rSo = new SerializedObject(renderer);
            var verbose = ToolRegistry.GetBool(args, "verbose");
            var moduleName = ToolRegistry.GetString(args, "module");
            ParticleModuleInfo only = null;
            if (!string.IsNullOrEmpty(moduleName))
            {
                only = ParticleModules.Find(moduleName);
                if (only == null) return ParticleModules.UnknownModule(moduleName);
            }

            var modules = new Dictionary<string, object>();
            foreach (var m in ParticleModules.All)
            {
                if (only != null && m != only) continue;
                var so = m.IsRenderer ? rSo : psSo;
                if (!m.IsRenderer && so.FindProperty(m.Prefix) == null) continue; // module absent in this Unity version
                var enabled = true;
                if (m.HasEnabled) enabled = so.FindProperty(m.Prefix + ".enabled")?.boolValue ?? false;
                if (!enabled && !verbose && only == null)
                {
                    modules[m.Name] = new Dictionary<string, object> { { "enabled", false } };
                    continue;
                }
                var values = ParticleModules.Read(so, m);
                if (m.Name == "emission") values["bursts"] = ParticleModules.ReadBursts(ps);
                modules[m.Name] = values;
            }

            var children = ps.GetComponentsInChildren<ParticleSystem>(true).Where(c => c != ps).Select(c => (object)ObjectRefResolver.HierarchyPath(c.gameObject)).ToList();
            var result = new Dictionary<string, object>
            {
                { "object", ObjectRefResolver.Describe(go) },
                { "state", State(ps) },
                { "modules", modules }
            };
            if (children.Count > 0) result["childSystems"] = children;
            return result;
        }

        private static Dictionary<string, object> State(ParticleSystem ps, bool withChildren = false)
        {
            var count = withChildren ? ps.GetComponentsInChildren<ParticleSystem>(true).Sum(p => p.particleCount) : ps.particleCount;
            return new Dictionary<string, object>
            {
                { "isPlaying", ps.isPlaying },
                { "isPaused", ps.isPaused },
                { "isEmitting", ps.isEmitting },
                { "isStopped", ps.isStopped },
                { "particleCount", count },
                { "time", Math.Round(ps.time, 4) },
                { "playMode", Application.isPlaying }
            };
        }

        // ── playback ──────────────────────────────────────────────────

        private static object Playback(string action, Dictionary<string, object> args)
        {
            var ps = EffectsCommon.ResolveComponent<ParticleSystem>(args, "target", "Target the GameObject that has the ParticleSystem.", out var err, searchChildren: true);
            if (ps == null) return err;
            var withChildren = ToolRegistry.GetBool(args, "withChildren", true);
            string note = null;
            switch (action)
            {
                case "play":
                    if (!Application.isPlaying)
                    {
                        ps.Simulate(0f, withChildren, true);
                        note = "Edit mode: the system plays in the Scene view preview while selected; for a deterministic frame use simulate {time} then camera_capture.";
                        Selection.activeGameObject = ps.gameObject;
                    }
                    ps.Play(withChildren);
                    break;
                case "stop":
                    ps.Stop(withChildren, ToolRegistry.GetBool(args, "clear", true) ? ParticleSystemStopBehavior.StopEmittingAndClear : ParticleSystemStopBehavior.StopEmitting);
                    break;
                case "pause":
                    ps.Pause(withChildren);
                    break;
                case "restart":
                    ps.Clear(withChildren);
                    ps.Simulate(0f, withChildren, true);
                    ps.Play(withChildren);
                    break;
                case "simulate":
                    {
                        var t = ToolRegistry.GetFloat(args, "time", 1f);
                        if (t < 0f || t > 600f) return ToolError.InvalidArgs("time must be between 0 and 600 seconds.");
                        var restart = ToolRegistry.GetBool(args, "restart", true);
                        ps.Simulate(t, withChildren, restart, true);
                        note = "Simulated and paused at this time; camera_capture now shows this state. play resumes it.";
                        break;
                    }
            }
            var result = new Dictionary<string, object>
            {
                { "action", action },
                { "object", ObjectRefResolver.Describe(ps.gameObject) },
                { "state", State(ps, withChildren) }
            };
            if (note != null) result["note"] = note;
            return result;
        }

#endif

        // ── Line / Trail ──────────────────────────────────────────────

        private static object CreateLine(Dictionary<string, object> args)
        {
            using (var scope = new AuthoringUndoScope("MCP create line"))
            {
                var go = EffectsCommon.CreateObject(args, "Line", null, out var err);
                if (go == null) return err;
                var lr = Undo.AddComponent<LineRenderer>(go);
                var so = new SerializedObject(lr);
                var changes = new List<object>();
                var problems = new List<object>();
                // Sensible defaults before the caller's values.
                Assign(so, "m_UseWorldSpace", ToolRegistry.GetBool(args, "worldSpace", true), changes, problems);
                if (!args.ContainsKey("width")) Assign(so, "m_Parameters.widthMultiplier", 0.1, changes, problems);
                if (!args.ContainsKey("points")) Assign(so, "m_Positions", new List<object> { new List<object> { 0.0, 0.0, 0.0 }, new List<object> { 0.0, 0.0, 1.0 } }, changes, problems);
                if (!ApplyLineArgs(so, args, changes, problems, out var material, out var materialError, defaultMaterial: true))
                {
                    scope.Revert();
                    return materialError ?? LineError("create_line", problems);
                }
                if (MutationGate.IsDryRun(args))
                {
                    var goName = go.name;
                    scope.Revert();
                    return DryRun("create_line", $"create a LineRenderer '{goName}'", changes);
                }
                so.ApplyModifiedPropertiesWithoutUndo();
                Selection.activeGameObject = go;
                var result = DescribeLine(lr);
                result["created"] = true;
                return result;
            }
        }

        private static object SetLine(Dictionary<string, object> args)
        {
            var go = EffectsCommon.ResolveGameObject(args, "target", out var err);
            if (go == null) return err;
            Renderer r = go.GetComponent<LineRenderer>();
            if (r == null) r = go.GetComponent<TrailRenderer>();
            if (r == null)
                return ToolError.Make(ToolErrorCodes.ObjectNotFound, $"'{go.name}' has no LineRenderer or TrailRenderer.", "create_line makes one; add_trail adds a TrailRenderer.", false);
            var so = new SerializedObject(r);
            var changes = new List<object>();
            var problems = new List<object>();
            if (r is TrailRenderer)
            {
                if (args.ContainsKey("time")) Assign(so, "m_Time", args["time"], changes, problems);
                if (args.ContainsKey("minVertexDistance")) Assign(so, "m_MinVertexDistance", args["minVertexDistance"], changes, problems);
            }
            if (!ApplyLineArgs(so, args, changes, problems, out _, out var materialError, defaultMaterial: false))
                return materialError ?? LineError("set_line", problems);
            if (changes.Count == 0) return ToolError.InvalidArgs("Nothing to set: pass points, width, color, material, loop, worldSpace or properties.");
            if (MutationGate.IsDryRun(args)) return DryRun("set_line", $"set {changes.Count} value(s) on {r.GetType().Name} '{go.name}'", changes);
            using (new AuthoringUndoScope("MCP set line " + go.name))
                so.ApplyModifiedProperties();
            var result = r is LineRenderer lr ? DescribeLine(lr) : DescribeTrail((TrailRenderer)r);
            result["changes"] = changes;
            return result;
        }

        private static object AddTrail(Dictionary<string, object> args)
        {
            var go = EffectsCommon.ResolveGameObject(args, "target", out var err);
            if (go == null) return err;
            using (var scope = new AuthoringUndoScope("MCP add trail " + go.name))
            {
                var tr = go.GetComponent<TrailRenderer>();
                var added = tr == null;
                if (added) tr = Undo.AddComponent<TrailRenderer>(go);
                var so = new SerializedObject(tr);
                var changes = new List<object>();
                var problems = new List<object>();
                if (args.ContainsKey("time") || added) Assign(so, "m_Time", args.TryGetValue("time", out var t) && t != null ? t : 0.5, changes, problems);
                if (args.ContainsKey("minVertexDistance") || added) Assign(so, "m_MinVertexDistance", args.TryGetValue("minVertexDistance", out var mv) && mv != null ? mv : 0.1, changes, problems);
                if (added && !args.ContainsKey("width")) Assign(so, "m_Parameters.widthCurve", new List<object> { new List<object> { 0.0, 1.0 }, new List<object> { 1.0, 0.0 } }, changes, problems);
                if (added && !args.ContainsKey("width")) Assign(so, "m_Parameters.widthMultiplier", 0.2, changes, problems);
                if (added && !args.ContainsKey("color")) Assign(so, "m_Parameters.colorGradient", new Dictionary<string, object> { { "colorKeys", new List<object> { new List<object> { 0.0, "#FFFFFF" }, new List<object> { 1.0, "#FFFFFF" } } }, { "alphaKeys", new List<object> { new List<object> { 0.0, 1.0 }, new List<object> { 1.0, 0.0 } } } }, changes, problems);
                if (!ApplyLineArgs(so, args, changes, problems, out _, out var materialError, defaultMaterial: added, allowPoints: false))
                {
                    scope.Revert();
                    return materialError ?? LineError("add_trail", problems);
                }
                if (MutationGate.IsDryRun(args))
                {
                    scope.Revert();
                    return DryRun("add_trail", (added ? "add a TrailRenderer to" : "update the TrailRenderer on") + $" '{go.name}'", changes);
                }
                if (added) so.ApplyModifiedPropertiesWithoutUndo(); else so.ApplyModifiedProperties();
                var result = DescribeTrail(tr);
                result["added"] = added;
                result["changes"] = changes;
                return result;
            }
        }

        private static Dictionary<string, object> DryRun(string action, string would, List<object> changes) => new Dictionary<string, object>
        {
            { "dryRun", true }, { "action", action }, { "would", would }, { "changes", changes },
            { "note", "Nothing was changed. Re-run without dryRun to apply." }
        };

        private static Dictionary<string, object> LineError(string what, List<object> problems) =>
            ToolError.Make(ToolErrorCodes.InvalidArgs, $"{what}: nothing was changed — " + SerializedEdit.Summarize(problems),
                "Fix the listed propertyProblems and retry.", false, new Dictionary<string, object> { { "propertyProblems", problems } });

        private static bool Assign(SerializedObject so, string path, object value, List<object> changes, List<object> problems, string label = null)
        {
            var prop = SerializedEdit.FindProperty(so, path);
            if (prop == null)
            {
                problems.Add(new Dictionary<string, object> { { "property", label ?? path }, { "error", $"no property '{path}' on {so.targetObject.GetType().Name}." } });
                return false;
            }
            var before = SerializedEdit.Snapshot(prop);
            if (!SerializedEdit.TryAssign(prop, value, out var error))
            {
                problems.Add(new Dictionary<string, object> { { "property", label ?? path }, { "propertyPath", prop.propertyPath }, { "error", error } });
                return false;
            }
            changes.Add(new Dictionary<string, object> { { "property", label ?? path }, { "propertyPath", prop.propertyPath }, { "before", before }, { "after", SerializedEdit.Snapshot(prop) } });
            return true;
        }

        /// <summary>points / width / color / material / loop / worldSpace / properties onto a Line- or TrailRenderer SerializedObject.</summary>
        private static bool ApplyLineArgs(SerializedObject so, Dictionary<string, object> args, List<object> changes, List<object> problems,
            out Material material, out Dictionary<string, object> materialError, bool defaultMaterial, bool allowPoints = true)
        {
            material = null;
            materialError = null;
            var isLine = so.targetObject is LineRenderer;
            if (allowPoints && isLine && args.TryGetValue("points", out var points) && points != null)
            {
                if (!(points is List<object> pl) || pl.Count < 1)
                    problems.Add(new Dictionary<string, object> { { "property", "points" }, { "error", "points expects a list of [x,y,z] positions." } });
                else Assign(so, "m_Positions", pl, changes, problems, "points");
            }
            if (isLine && args.TryGetValue("loop", out var loop) && loop != null) Assign(so, "m_Loop", loop, changes, problems, "loop");
            if (isLine && args.TryGetValue("worldSpace", out var ws) && ws != null && !changes.OfType<Dictionary<string, object>>().Any(c => (string)c["property"] == "m_UseWorldSpace"))
                Assign(so, "m_UseWorldSpace", ws, changes, problems, "worldSpace");

            if (args.TryGetValue("width", out var width) && width != null)
            {
                if (SerializedEdit.TryDouble(width, out var w))
                {
                    Assign(so, "m_Parameters.widthMultiplier", w, changes, problems, "width");
                    Assign(so, "m_Parameters.widthCurve", 1.0, changes, problems, "width");
                }
                else if (width is List<object> wl && wl.Count == 2 && SerializedEdit.TryDouble(wl[0], out var w0) && SerializedEdit.TryDouble(wl[1], out var w1) && !(wl[0] is List<object>))
                {
                    var max = Math.Max(Math.Abs(w0), Math.Abs(w1));
                    if (max <= 0) max = 1;
                    Assign(so, "m_Parameters.widthMultiplier", max, changes, problems, "width");
                    Assign(so, "m_Parameters.widthCurve", new Dictionary<string, object> { { "keys", new List<object> { new List<object> { 0.0, w0 / max }, new List<object> { 1.0, w1 / max } } }, { "tangents", "linear" } }, changes, problems, "width");
                }
                else if (width is Dictionary<string, object> wd && wd.ContainsKey("curve"))
                {
                    Assign(so, "m_Parameters.widthCurve", wd["curve"], changes, problems, "width");
                    Assign(so, "m_Parameters.widthMultiplier", wd.TryGetValue("multiplier", out var mult) && mult != null ? mult : 1.0, changes, problems, "width");
                }
                else
                {
                    Assign(so, "m_Parameters.widthCurve", width, changes, problems, "width");
                    Assign(so, "m_Parameters.widthMultiplier", 1.0, changes, problems, "width");
                }
            }

            if (args.TryGetValue("color", out var color) && color != null)
            {
                object gradient = color;
                // [startColor, endColor] → a two-key gradient (lines/trails have no "random between").
                if (color is List<object> cl && cl.Count == 2 && cl.All(c => c is string || c is Dictionary<string, object> cd && !cd.ContainsKey("t") && !cd.ContainsKey("time")))
                    gradient = new List<object> { new List<object> { 0.0, cl[0] }, new List<object> { 1.0, cl[1] } };
                Assign(so, "m_Parameters.colorGradient", gradient, changes, problems, "color");
            }

            if (args.TryGetValue("properties", out var rawProps) && rawProps is Dictionary<string, object> props)
            {
                foreach (var kv in props)
                {
                    var prop = SerializedEdit.FindProperty(so, kv.Key) ?? SerializedEdit.FindProperty(so, "m_Parameters." + kv.Key);
                    if (prop == null)
                    {
                        var p = SerializedEdit.UnknownProperty(so, kv.Key);
                        problems.Add(p);
                        continue;
                    }
                    Assign(so, prop.propertyPath, kv.Value, changes, problems, kv.Key);
                }
            }

            var hasMaterial = args.TryGetValue("material", out var matRaw) && matRaw != null && !(matRaw is string ms && ms.Length == 0);
            if (hasMaterial)
            {
                material = EffectMaterials.Resolve(matRaw, out materialError);
                if (material == null) return false;
            }
            else if (defaultMaterial && !MutationGate.IsDryRun(args))
            {
                material = EffectMaterials.Get("alpha", out _, out _);
            }
            if (material != null)
            {
                var mats = so.FindProperty("m_Materials");
                if (mats.arraySize < 1) mats.arraySize = 1;
                var el = mats.GetArrayElementAtIndex(0);
                var before = el.objectReferenceValue != null ? el.objectReferenceValue.name : null;
                el.objectReferenceValue = material;
                changes.Add(new Dictionary<string, object> { { "property", "material" }, { "propertyPath", el.propertyPath }, { "before", before }, { "after", material.name } });
            }
            return problems.Count == 0;
        }

        private static Dictionary<string, object> DescribeLine(LineRenderer lr)
        {
            var positions = new Vector3[lr.positionCount];
            lr.GetPositions(positions);
            return new Dictionary<string, object>
            {
                { "object", ObjectRefResolver.Describe(lr.gameObject) },
                { "type", "LineRenderer" },
                { "points", positions.Take(64).Select(p => (object)new List<object> { Math.Round(p.x, 4), Math.Round(p.y, 4), Math.Round(p.z, 4) }).ToList() },
                { "positionCount", lr.positionCount },
                { "loop", lr.loop },
                { "worldSpace", lr.useWorldSpace },
                { "widthMultiplier", Math.Round(lr.widthMultiplier, 4) },
                { "widthCurve", CurveValues.CurveToJson(lr.widthCurve) },
                { "color", CurveValues.GradientToJson(lr.colorGradient) },
                { "material", lr.sharedMaterial != null ? lr.sharedMaterial.name : null }
            };
        }

        private static Dictionary<string, object> DescribeTrail(TrailRenderer tr) => new Dictionary<string, object>
        {
            { "object", ObjectRefResolver.Describe(tr.gameObject) },
            { "type", "TrailRenderer" },
            { "time", Math.Round(tr.time, 4) },
            { "minVertexDistance", Math.Round(tr.minVertexDistance, 4) },
            { "emitting", tr.emitting },
            { "widthMultiplier", Math.Round(tr.widthMultiplier, 4) },
            { "widthCurve", CurveValues.CurveToJson(tr.widthCurve) },
            { "color", CurveValues.GradientToJson(tr.colorGradient) },
            { "material", tr.sharedMaterial != null ? tr.sharedMaterial.name : null }
        };
    }
}

#endif
