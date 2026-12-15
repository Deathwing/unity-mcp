// RenderingTools.Lighting — native lighting setup for manage_rendering (no
// pipeline package needed): the active scene's RenderSettings (environment
// lighting, skybox, fog, reflections) and LightingSettings asset (bake
// settings) through SerializedObject + SerializedEdit, plus lightmap baking
// (Lightmapping.BakeAsync with status / cancel / wait), reflection-probe
// baking and clearing baked data.
//
// bake_lighting wait:true is an async handler: it observes unity_cancel
// (→ Lightmapping.Cancel), reports progress on the heartbeat and can be
// detached (detach:true + unity_job) like any long tool call.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;

using UnityEditor;
using UnityEditor.SceneManagement;

using UnityEngine;
using UnityEngine.SceneManagement;

namespace UnityMCP
{
    internal static partial class RenderingTools
    {
        /// <summary>Scene RenderSettings aliases; the first EnvironmentKeyCount entries are the curated get_lighting view.</summary>
        internal static readonly (string alias, string path)[] EnvironmentAliases =
        {
            ("ambientMode", "m_AmbientMode"),
            ("ambientIntensity", "m_AmbientIntensity"),
            ("ambientSkyColor", "m_AmbientSkyColor"),
            ("ambientEquatorColor", "m_AmbientEquatorColor"),
            ("ambientGroundColor", "m_AmbientGroundColor"),
            ("skybox", "m_SkyboxMaterial"),
            ("sun", "m_Sun"),
            ("fog", "m_Fog"),
            ("fogMode", "m_FogMode"),
            ("fogColor", "m_FogColor"),
            ("fogDensity", "m_FogDensity"),
            ("fogStart", "m_LinearFogStart"),
            ("fogEnd", "m_LinearFogEnd"),
            ("defaultReflectionMode", "m_DefaultReflectionMode"),
            ("defaultReflectionResolution", "m_DefaultReflectionResolution"),
            ("customReflection", "m_CustomReflection"),
            ("reflectionIntensity", "m_ReflectionIntensity"),
            ("reflectionBounces", "m_ReflectionBounces"),
            ("subtractiveShadowColor", "m_SubtractiveShadowColor"),
            // extra spellings
            ("ambientSource", "m_AmbientMode"),
            ("ambientLight", "m_AmbientSkyColor"),
            ("skyboxMaterial", "m_SkyboxMaterial"),
            ("fogStartDistance", "m_LinearFogStart"),
            ("fogEndDistance", "m_LinearFogEnd"),
            ("linearFogStart", "m_LinearFogStart"),
            ("linearFogEnd", "m_LinearFogEnd"),
            ("reflectionSource", "m_DefaultReflectionMode"),
            ("customReflectionTexture", "m_CustomReflection"),
            ("haloStrength", "m_HaloStrength"),
            ("flareStrength", "m_FlareStrength"),
        };
        internal const int EnvironmentKeyCount = 19;

        /// <summary>LightingSettings aliases (C# API names → serialized paths); the first BakeKeyCount are curated.</summary>
        internal static readonly (string alias, string path)[] BakeAliases =
        {
            ("bakedGI", "m_EnableBakedLightmaps"),
            ("realtimeGI", "m_EnableRealtimeLightmaps"),
            ("lightmapper", "m_BakeBackend"),
            ("mixedBakeMode", "m_MixedBakeMode"),
            ("lightmapResolution", "m_BakeResolution"),
            ("indirectResolution", "m_RealtimeResolution"),
            ("lightmapMaxSize", "m_LightmapMaxSize"),
            ("lightmapPadding", "m_Padding"),
            ("lightmapCompression", "m_LightmapCompression"),
            ("directionality", "m_LightmapsBakeMode"),
            ("ao", "m_AO"),
            ("aoMaxDistance", "m_AOMaxDistance"),
            ("maxBounces", "m_PVRBounces"),
            ("directSamples", "m_PVRDirectSampleCount"),
            ("indirectSamples", "m_PVRSampleCount"),
            ("environmentSamples", "m_PVREnvironmentSampleCount"),
            ("filteringMode", "m_PVRFilteringMode"),
            ("albedoBoost", "m_AlbedoBoost"),
            ("indirectScale", "m_IndirectOutputScale"),
            ("realtimeEnvironmentLighting", "m_RealtimeEnvironmentLighting"),
            // extra spellings
            ("directionalityMode", "m_LightmapsBakeMode"),
            ("compressLightmaps", "m_LightmapCompression"),
            ("bounces", "m_PVRBounces"),
            ("directSampleCount", "m_PVRDirectSampleCount"),
            ("indirectSampleCount", "m_PVRSampleCount"),
            ("environmentSampleCount", "m_PVREnvironmentSampleCount"),
            ("bakeResolution", "m_BakeResolution"),
            ("padding", "m_Padding"),
            ("minBounces", "m_PVRMinBounces"),
        };
        internal const int BakeKeyCount = 20;

        /// <summary>Int-serialized enum fields of RenderSettings (names accepted / reported).</summary>
        internal static readonly Dictionary<string, Type> EnvironmentEnums = new Dictionary<string, Type>(StringComparer.Ordinal)
        {
            { "m_AmbientMode", typeof(UnityEngine.Rendering.AmbientMode) },
            { "m_FogMode", typeof(FogMode) },
            { "m_DefaultReflectionMode", typeof(UnityEngine.Rendering.DefaultReflectionMode) },
        };

        /// <summary>Int-serialized enum fields of LightingSettings (names accepted / reported).</summary>
        internal static readonly Dictionary<string, Type> BakeEnums = new Dictionary<string, Type>(StringComparer.Ordinal)
        {
            { "m_BakeBackend", typeof(LightingSettings.Lightmapper) },
            { "m_MixedBakeMode", typeof(MixedLightingMode) },
            { "m_LightmapsBakeMode", typeof(LightmapsMode) },
            { "m_LightmapCompression", typeof(LightmapCompression) },
            { "m_PVRFilteringMode", typeof(LightingSettings.FilterMode) },
        };

        // ── Settings objects ──────────────────────────────────────────

        /// <summary>The active scene's RenderSettings object (internal RenderSettings.GetRenderSettings()).</summary>
        internal static UnityEngine.Object RenderSettingsObject()
        {
            var m = typeof(RenderSettings).GetMethod("GetRenderSettings", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            try { return m?.Invoke(null, null) as UnityEngine.Object; }
            catch { return null; }
        }

        internal static LightingSettings SceneLightingSettings()
        {
            return Lightmapping.TryGetLightingSettings(out var s) ? s : null;
        }

        private static Dictionary<string, object> DescribeLightingSettings(LightingSettings ls)
        {
            if (ls == null) return null;
            var so = new SerializedObject(ls);
            var d = new Dictionary<string, object>
            {
                { "asset", ObjectRefResolver.Describe(ls) },
                { "settings", Curated(so, BakeAliases, BakeKeyCount, BakeEnums) }
            };
            return d;
        }

        private static Dictionary<string, object> LightsSummary()
        {
            var counts = new Dictionary<string, object> { { "realtime", 0 }, { "mixed", 0 }, { "baked", 0 } };
            foreach (var l in ScreenGeometry.FindAll<Light>())
            {
                if (l == null || EditorUtility.IsPersistent(l)) continue;
                var key = l.lightmapBakeType == LightmapBakeType.Baked ? "baked" : l.lightmapBakeType == LightmapBakeType.Mixed ? "mixed" : "realtime";
                counts[key] = (int)counts[key] + 1;
            }
            return counts;
        }

        // ── get_lighting / set_lighting ───────────────────────────────

        private static object GetLighting(Dictionary<string, object> args)
        {
            var rs = RenderSettingsObject();
            var scene = SceneManager.GetActiveScene();
            var result = new Dictionary<string, object>
            {
                { "scene", string.IsNullOrEmpty(scene.path) ? scene.name + " (unsaved)" : scene.path }
            };
            if (rs != null) result["environment"] = Curated(new SerializedObject(rs), EnvironmentAliases, EnvironmentKeyCount, EnvironmentEnums);
            else result["environmentError"] = "RenderSettings object unavailable in this Unity version.";
            var ls = SceneLightingSettings();
            result["lightingSettings"] = ls != null ? (object)DescribeLightingSettings(ls) : "none (the scene uses the default settings; set_lighting {lightingSettingsPath} creates and assigns an asset)";
            result["lights"] = LightsSummary();
            result["reflectionProbes"] = ScreenGeometry.FindAll<ReflectionProbe>().Count(p => p != null && !EditorUtility.IsPersistent(p));
            result["bake"] = BakeStatusDict();
            result["aliases"] = new Dictionary<string, object>
            {
                { "properties", EnvironmentAliases.Select(a => (object)a.alias).ToList() },
                { "bakeSettings", BakeAliases.Select(a => (object)a.alias).ToList() }
            };
            return result;
        }

        private static object SetLighting(Dictionary<string, object> args)
        {
            if (args.TryGetValue("properties", out var pAny) && pAny != null && !(pAny is Dictionary<string, object>))
                return ToolError.InvalidArgs("properties must be an object {alias or m_ path: value} (get_lighting lists the aliases).");
            if (args.TryGetValue("bakeSettings", out var bAny) && bAny != null && !(bAny is Dictionary<string, object>))
                return ToolError.InvalidArgs("bakeSettings must be an object {alias or m_ path: value} (get_lighting lists the aliases).");
            var properties = args.TryGetValue("properties", out var p) ? p as Dictionary<string, object> : null;
            var bake = args.TryGetValue("bakeSettings", out var b) ? b as Dictionary<string, object> : null;
            var lsPathRaw = ToolRegistry.GetString(args, "lightingSettingsPath");
            if ((properties == null || properties.Count == 0) && (bake == null || bake.Count == 0) && string.IsNullOrEmpty(lsPathRaw))
                return ToolError.InvalidArgs("Pass properties (environment/fog), bakeSettings and/or lightingSettingsPath.",
                    null, "get_lighting lists the aliases, e.g. {properties:{fog:true, fogColor:'#8899AA'}, bakeSettings:{lightmapResolution:20}}.");
            if (EditorApplication.isPlaying)
                return ToolError.NotSupported("Lighting settings cannot be edited in play mode (changes would be lost).", "Exit play mode (manage_editor stop) first.");

            var envChanges = new List<object>();
            var bakeChanges = new List<object>();
            var problems = new List<object>();

            SerializedObject envSo = null;
            if (properties != null && properties.Count > 0)
            {
                var rs = RenderSettingsObject();
                if (rs == null) return ToolError.NotSupported("RenderSettings object unavailable in this Unity version.");
                envSo = new SerializedObject(rs);
                if (!TryApplyAliased(envSo, properties, EnvironmentAliases, envChanges, problems, EnvironmentEnums))
                    return PropertyError("set_lighting properties", problems, "get_lighting lists the aliases; exact m_ paths of RenderSettings work too.");
            }

            string newLsPath = null;
            var lsExists = false;
            if (!string.IsNullOrEmpty(lsPathRaw))
            {
                if (!AuthoringAssets.TryResolveNewAssetPath(lsPathRaw, ".lighting", "lightingSettingsPath", out newLsPath, out var pathError)) return pathError;
                lsExists = AuthoringAssets.Exists(newLsPath);
                if (lsExists && !ToolRegistry.GetBool(args, "overwrite"))
                {
                    // An existing LightingSettings asset is simply assigned.
                    if (!(AssetDatabase.LoadMainAssetAtPath(newLsPath) is LightingSettings))
                        return AuthoringAssets.ExistsError(newLsPath, "lightingSettingsPath", "pass overwrite:true to replace it");
                }
            }

            var current = SceneLightingSettings();
            var overwrite = ToolRegistry.GetBool(args, "overwrite");
            var existingAtPath = newLsPath != null ? AssetDatabase.LoadMainAssetAtPath(newLsPath) as LightingSettings : null;
            var createNew = newLsPath != null && (existingAtPath == null || overwrite);
            LightingSettings fresh = createNew ? new LightingSettings() : null;
            var bakeTarget = newLsPath != null ? (createNew ? fresh : existingAtPath) : current;
            SerializedObject bakeSo = null;
            try
            {
                if (bake != null && bake.Count > 0)
                {
                    if (bakeTarget == null)
                        return ToolError.InvalidArgs("The active scene has no LightingSettings asset to edit.", null,
                            "Pass lightingSettingsPath (e.g. 'Lighting/Main.lighting') to create and assign one in the same call.");
                    bakeSo = new SerializedObject(bakeTarget);
                    if (!TryApplyAliased(bakeSo, bake, BakeAliases, bakeChanges, problems, BakeEnums))
                        return PropertyError("set_lighting bakeSettings", problems, "get_lighting lists the aliases; exact m_ paths of LightingSettings work too.");
                }

                var description = new List<string>();
                if (envChanges.Count > 0) description.Add($"{envChanges.Count} environment value(s) on scene '{SceneManager.GetActiveScene().name}'");
                if (newLsPath != null) description.Add((createNew ? (lsExists ? "REPLACE, create and assign" : "create and assign") : "assign") + $" LightingSettings '{newLsPath}'");
                if (bakeChanges.Count > 0) description.Add($"{bakeChanges.Count} bake setting(s)");
                var gate = MutationGate.Check(args, "set_lighting", "set " + string.Join(", ", description), createNew && lsExists,
                    () => new Dictionary<string, object> { { "environmentChanges", envChanges }, { "bakeChanges", bakeChanges }, { "lightingSettingsPath", newLsPath } });
                if (gate != null) return gate;

                // Everything that can still fail happens before the first setting is applied.
                if (createNew && !AuthoringAssets.EnsureParentFolders(newLsPath, out var folderError))
                    return ToolError.Make(ToolErrorCodes.ToolError, folderError);

                using (new AuthoringUndoScope("MCP set lighting"))
                {
                    if (envSo != null) envSo.ApplyModifiedProperties();
                    if (newLsPath != null)
                    {
                        LightingSettings assigned;
                        if (createNew)
                        {
                            if (lsExists) AssetDatabase.DeleteAsset(newLsPath);
                            fresh.name = Path.GetFileNameWithoutExtension(newLsPath);
                            bakeSo?.ApplyModifiedPropertiesWithoutUndo();
                            AssetDatabase.CreateAsset(fresh, newLsPath);
                            assigned = fresh;
                            fresh = null; // now owned by the AssetDatabase
                        }
                        else
                        {
                            assigned = existingAtPath;
                            bakeSo?.ApplyModifiedProperties();
                        }
                        Lightmapping.lightingSettings = assigned;
                    }
                    else bakeSo?.ApplyModifiedProperties();
                }

                var ls = SceneLightingSettings();
                if (ls != null)
                {
                    EditorUtility.SetDirty(ls);
                    AssetDatabase.SaveAssetIfDirty(ls);
                }
                var scene = SceneManager.GetActiveScene();
                if (envSo != null || newLsPath != null) EditorSceneManager.MarkSceneDirty(scene);
                if (envSo != null) Refresh(envChanges, envSo.targetObject);
                if (ls != null && bakeChanges.Count > 0) Refresh(bakeChanges, ls);

                var result = new Dictionary<string, object>
                {
                    { "set", true },
                    { "environmentChanges", envChanges },
                    { "bakeChanges", bakeChanges },
                    { "lightingSettings", DescribeLightingSettings(ls) },
                    { "sceneDirty", scene.isDirty },
                    { "note", "Environment values live in the scene: save it (manage_scene save) to keep them. Bake settings are saved in the LightingSettings asset." }
                };
                return result;
            }
            finally
            {
                if (fresh != null) UnityEngine.Object.DestroyImmediate(fresh);
            }
        }

        // ── Bake tracking ─────────────────────────────────────────────

        internal static class BakeTracker
        {
            public static DateTime? StartedUtc;
            public static DateTime? FinishedUtc;
            public static string Outcome; // running | completed | canceled | failed
            public static string Mode;
            private static bool s_Hooked;

            public static void Hook()
            {
                if (s_Hooked) return;
                s_Hooked = true;
                Lightmapping.bakeCompleted += OnCompleted;
#if UNITY_6000_0_OR_NEWER
                Lightmapping.bakeCancelled += OnCancelled;
#endif
            }

            public static void Begin(string mode)
            {
                Hook();
                StartedUtc = DateTime.UtcNow;
                FinishedUtc = null;
                Outcome = "running";
                Mode = mode;
            }

            private static void OnCompleted()
            {
                if (Outcome != "running") return;
                Outcome = "completed";
                FinishedUtc = DateTime.UtcNow;
            }

            private static void OnCancelled() => MarkCanceled();

            public static void MarkCanceled()
            {
                if (Outcome != "running") return;
                Outcome = "canceled";
                FinishedUtc = DateTime.UtcNow;
            }

            /// <summary>Settle the outcome once Lightmapping stopped without an event.</summary>
            public static void Settle()
            {
                if (Outcome == "running" && !Lightmapping.isRunning)
                {
                    Outcome = "completed";
                    FinishedUtc = DateTime.UtcNow;
                }
            }
        }

        internal static Dictionary<string, object> BakeStatusDict()
        {
            BakeTracker.Settle();
            var running = Lightmapping.isRunning;
            var d = new Dictionary<string, object>
            {
                { "running", running },
                { "lightmapCount", LightmapSettings.lightmaps?.Length ?? 0 }
            };
            if (running) d["progress"] = Math.Round(Lightmapping.buildProgress, 4);
            var lda = Lightmapping.lightingDataAsset;
            // Unity 6 hands out a built-in placeholder (Resources/unity_builtin_extra) before the first bake.
            var ldaPath = lda != null ? AssetDatabase.GetAssetPath(lda) : null;
            d["lightingDataAsset"] = ldaPath != null && ldaPath.StartsWith("Assets/", StringComparison.Ordinal) ? ldaPath : null;
            if (BakeTracker.StartedUtc.HasValue)
            {
                var last = new Dictionary<string, object>
                {
                    { "outcome", BakeTracker.Outcome },
                    { "mode", BakeTracker.Mode },
                    { "startedAt", BakeTracker.StartedUtc.Value.ToString("o") },
                    { "elapsedSeconds", Math.Round(((BakeTracker.FinishedUtc ?? DateTime.UtcNow) - BakeTracker.StartedUtc.Value).TotalSeconds, 2) }
                };
                if (BakeTracker.FinishedUtc.HasValue) last["finishedAt"] = BakeTracker.FinishedUtc.Value.ToString("o");
                d["lastBake"] = last;
            }
            return d;
        }

        private static object BakeStatus() => BakeStatusDict();

        private static object BakeLighting(Dictionary<string, object> args)
        {
            if (EditorApplication.isPlaying || EditorApplication.isPlayingOrWillChangePlaymode)
                return ToolError.NotSupported("Lighting cannot be baked in play mode.", "Exit play mode (manage_editor stop) first.");
            if (Lightmapping.isRunning)
                return ToolError.Make("BAKE_IN_PROGRESS", "A lighting bake is already running.", "Poll manage_rendering {action:\"bake_status\"}, or stop it with manage_rendering {action:\"bake_cancel\"}.", true,
                    new Dictionary<string, object> { { "status", BakeStatusDict() } });
            var isAsync = ToolRegistry.GetBool(args, "async", true);
            var wait = ToolRegistry.GetBool(args, "wait");
            var scene = SceneManager.GetActiveScene();
            var gate = MutationGate.Check(args, "bake_lighting",
                $"bake lighting for '{(string.IsNullOrEmpty(scene.path) ? scene.name : scene.path)}' ({(isAsync ? "async" : "blocking")}) — replaces its lightmaps / LightingData", false,
                () => new Dictionary<string, object> { { "lights", LightsSummary() } });
            if (gate != null) return gate;
            var warnings = new List<object>();
            if (string.IsNullOrEmpty(scene.path))
                warnings.Add("The scene is not saved: Unity keeps the baked data in memory only (no LightingData asset) — save the scene (manage_scene save) before baking to persist it.");

            if (!isAsync)
            {
                BakeTracker.Begin("blocking");
                bool ok;
                LongOperations.Current = "bake_lighting";
                try { ok = Lightmapping.Bake(); }
                finally { LongOperations.Current = ""; }
                if (!ok) BakeTracker.Outcome = "failed";
                BakeTracker.Settle();
                var r = BakeStatusDict();
                r["started"] = true;
                r["succeeded"] = ok;
                if (warnings.Count > 0) r["warnings"] = warnings;
                return r;
            }

            BakeTracker.Begin("async");
            if (!Lightmapping.BakeAsync())
            {
                BakeTracker.Outcome = "failed";
                BakeTracker.FinishedUtc = DateTime.UtcNow;
                return ToolError.Make(ToolErrorCodes.ToolError, "Lightmapping.BakeAsync refused to start.",
                    "Check read_console for the reason (no baked/mixed lights or contributors, unsupported lightmapper, editor busy).", true);
            }
            if (wait) return WaitForBakeAsync(Math.Max(1, ToolRegistry.GetInt(args, "timeoutSeconds", 300)), warnings);
            var result = BakeStatusDict();
            result["started"] = true;
            result["next"] = "Poll manage_rendering {action:\"bake_status\"} (or wait_for), stop with manage_rendering {action:\"bake_cancel\"}; manage_rendering {action:\"bake_lighting\", wait:true} blocks instead.";
            if (warnings.Count > 0) result["warnings"] = warnings;
            return result;
        }

        private static async Task<object> WaitForBakeAsync(int timeoutSeconds, List<object> warnings)
        {
            var outcome = "completed";
            var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
            while (Lightmapping.isRunning)
            {
                if (McpCancellation.IsCancellationRequested)
                {
                    Lightmapping.Cancel();
                    BakeTracker.MarkCanceled();
                    outcome = "canceled";
                    break;
                }
                if (DateTime.UtcNow > deadline) { outcome = "timeout"; break; }
                EditorAutoTick.ArmAuto(1000);
                var pct = Lightmapping.buildProgress;
                McpProgress.Report("bake_lighting", $"baking lighting: {Math.Round(pct * 100, 1)}%", pct: pct);
                await Task.Delay(200);
            }
            var d = BakeStatusDict();
            // The bake can stop for other reasons than finishing (bake_cancel from another
            // call, the Lighting window's Cancel, a failure): report what the tracker saw.
            if (outcome == "completed")
                outcome = BakeOutcomeAfterStop(BakeTracker.Outcome);
            d["outcome"] = outcome;
            if (outcome == "failed") d["note"] = "The bake stopped without completing — read_console shows why.";
            if (outcome == "canceled") d["canceled"] = true;
            if (outcome == "timeout") d["note"] = $"Stopped waiting after {timeoutSeconds}s; the bake keeps running — poll manage_rendering {{action:\"bake_status\"}} or stop it with manage_rendering {{action:\"bake_cancel\"}}.";
            if (warnings.Count > 0) d["warnings"] = warnings;
            return d;
        }

        /// <summary>The wait outcome once Lightmapping stopped: the tracker's canceled / failed wins over "completed".</summary>
        internal static string BakeOutcomeAfterStop(string trackerOutcome)
        {
            switch (trackerOutcome)
            {
                case "canceled": return "canceled";
                case "failed": return "failed";
                default: return "completed";
            }
        }

        private static object BakeCancel(Dictionary<string, object> args)
        {
            if (!Lightmapping.isRunning)
            {
                var idle = BakeStatusDict();
                idle["canceled"] = false;
                idle["note"] = "No bake is running.";
                return idle;
            }
            Lightmapping.Cancel();
            BakeTracker.MarkCanceled();
            var d = BakeStatusDict();
            d["canceled"] = true;
            return d;
        }

        private static object ClearBaked(Dictionary<string, object> args)
        {
            if (Lightmapping.isRunning)
                return ToolError.Make("BAKE_IN_PROGRESS", "A lighting bake is running.", "bake_cancel first.", true);
            var scene = SceneManager.GetActiveScene();
            var lightmaps = LightmapSettings.lightmaps?.Length ?? 0;
            var gate = MutationGate.Check(args, "clear_baked",
                $"clear the baked lighting of '{(string.IsNullOrEmpty(scene.path) ? scene.name : scene.path)}': {lightmaps} lightmap(s)" + (BakeStatusDict()["lightingDataAsset"] is string ldaPath ? $" and LightingData '{ldaPath}'" : "") + " (files deleted; not undoable)",
                true, () => new Dictionary<string, object> { { "lightmapCount", lightmaps } });
            if (gate != null) return gate;
            Lightmapping.Clear();
            Lightmapping.ClearLightingDataAsset();
            var d = BakeStatusDict();
            d["cleared"] = true;
            d["lightmapsBefore"] = lightmaps;
            return d;
        }

        // ── bake_reflection_probes ────────────────────────────────────

        private static object BakeReflectionProbes(Dictionary<string, object> args)
        {
            if (EditorApplication.isPlaying)
                return ToolError.NotSupported("Reflection probes cannot be baked in play mode.", "Exit play mode first.");
            List<ReflectionProbe> probes;
            if (args.TryGetValue("target", out var raw) && raw != null && raw.ToString().Length > 0)
            {
                var o = ResolveHandle(raw, out var why);
                var probe = o as ReflectionProbe ?? (o as GameObject)?.GetComponent<ReflectionProbe>() ?? (o as Component)?.GetComponent<ReflectionProbe>();
                if (probe == null)
                    return o == null ? ToolError.NotFound($"ReflectionProbe {raw}", new[] { why }) : ToolError.InvalidArgs($"'{o.name}' has no ReflectionProbe.");
                probes = new List<ReflectionProbe> { probe };
            }
            else probes = ScreenGeometry.FindAll<ReflectionProbe>().Where(p => p != null && !EditorUtility.IsPersistent(p) && p.isActiveAndEnabled).ToList();

            if (probes.Count == 0)
                return new Dictionary<string, object> { { "baked", 0 }, { "probes", new List<object>() }, { "note", "No active ReflectionProbe in the open scenes." } };

            var planned = new List<(ReflectionProbe probe, string path)>();
            var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in probes)
            {
                string path = null;
                if (p.mode != UnityEngine.Rendering.ReflectionProbeMode.Realtime)
                {
                    if (!TryProbePath(p, taken, out path, out var pathError)) return pathError;
                    taken.Add(path);
                }
                planned.Add((p, path));
            }
            var gate = MutationGate.Check(args, "bake_reflection_probes", $"bake {planned.Count} reflection probe(s)", false,
                () => new Dictionary<string, object> { { "probes", planned.Select(x => (object)new Dictionary<string, object> { { "probe", ObjectRefResolver.HierarchyPath(x.probe.gameObject) }, { "mode", x.probe.mode.ToString() }, { "path", x.path } }).ToList() } });
            if (gate != null) return gate;

            var results = new List<object>();
            var ok = 0;
            using (new AuthoringUndoScope("MCP bake reflection probes"))
            {
                foreach (var (p, path) in planned)
                {
                    var r = new Dictionary<string, object> { { "probe", ObjectRefResolver.Describe(p.gameObject) }, { "mode", p.mode.ToString() } };
                    try
                    {
                        if (p.mode == UnityEngine.Rendering.ReflectionProbeMode.Realtime)
                        {
                            p.RenderProbe();
                            r["rendered"] = true;
                            ok++;
                        }
                        else
                        {
                            if (!AuthoringAssets.EnsureParentFolders(path, out var folderError)) { r["error"] = folderError; results.Add(r); continue; }
                            var baked = Lightmapping.BakeReflectionProbe(p, path);
                            r["path"] = path;
                            r["baked"] = baked;
                            if (baked)
                            {
                                AssetDatabase.ImportAsset(path);
                                var tex = AssetDatabase.LoadAssetAtPath<Texture>(path);
                                Undo.RecordObject(p, "Bake Reflection Probe");
                                if (p.mode == UnityEngine.Rendering.ReflectionProbeMode.Custom) p.customBakedTexture = tex;
                                else p.bakedTexture = tex;
                                ok++;
                            }
                        }
                    }
                    catch (Exception ex) { r["error"] = ex.Message; }
                    results.Add(r);
                }
            }
            return new Dictionary<string, object>
            {
                { "baked", ok },
                { "total", planned.Count },
                { "probes", results },
                { "note", "Baked-mode probes are also re-baked (and stored in the LightingData) by bake_lighting." }
            };
        }

        /// <summary>
        /// Where a probe's baked cubemap goes. A probe that already owns a baked texture asset
        /// re-bakes into that same file (its own). Otherwise a NEW unique file is picked next to
        /// the scene (Unity's layout: &lt;scene folder&gt;/&lt;scene&gt;/ReflectionProbe-&lt;name&gt;.exr, made
        /// unique with AssetDatabase.GenerateUniqueAssetPath) — never another probe's file and
        /// never one already planned in this call (<paramref name="taken"/>).
        /// </summary>
        internal static bool TryProbePath(ReflectionProbe p, ICollection<string> taken, out string path, out Dictionary<string, object> error)
        {
            error = null;
            path = null;
            var own = p.mode == UnityEngine.Rendering.ReflectionProbeMode.Custom ? p.customBakedTexture : p.bakedTexture;
            var ownPath = own != null ? AssetDatabase.GetAssetPath(own) : null;
            if (!string.IsNullOrEmpty(ownPath) && ownPath.StartsWith("Assets/", StringComparison.Ordinal)
                && ownPath.EndsWith(".exr", StringComparison.OrdinalIgnoreCase) && !taken.Contains(ownPath) && !SharedByAnotherProbe(p, own))
            {
                path = ownPath;
                return true;
            }

            var scene = p.gameObject.scene;
            var fileName = $"ReflectionProbe-{SafeProbeName(p.name)}.exr";
            string candidate;
            if (!string.IsNullOrEmpty(scene.path))
            {
                var dir = Path.GetDirectoryName(scene.path)?.Replace('\\', '/');
                candidate = $"{dir}/{Path.GetFileNameWithoutExtension(scene.path)}/{fileName}";
            }
            else if (!AuthoringAssets.TryResolveNewAssetPath("ReflectionProbes/" + fileName, ".exr", "probe path", out candidate, out error)) return false;

            path = UniqueProbePath(candidate, taken);
            return true;
        }

        /// <summary>
        /// <paramref name="candidate"/> when free, else Unity-style "Name 1.exr", "Name 2.exr", …
        /// (AssetDatabase.GenerateUniqueAssetPath when the folder exists), skipping
        /// <paramref name="taken"/> paths.
        /// </summary>
        internal static string UniqueProbePath(string candidate, ICollection<string> taken)
        {
            bool Free(string c) => !taken.Contains(c) && !File.Exists(c) && AssetDatabase.LoadMainAssetAtPath(c) == null;
            if (Free(candidate)) return candidate;
            var folder = Path.GetDirectoryName(candidate)?.Replace('\\', '/');
            if (!string.IsNullOrEmpty(folder) && AssetDatabase.IsValidFolder(folder))
            {
                var generated = AssetDatabase.GenerateUniqueAssetPath(candidate);
                if (!string.IsNullOrEmpty(generated) && Free(generated)) return generated;
            }
            var stem = candidate.Substring(0, candidate.Length - ".exr".Length);
            for (var i = 1; ; i++)
            {
                var c = $"{stem} {i}.exr";
                if (Free(c)) return c;
            }
        }

        private static bool SharedByAnotherProbe(ReflectionProbe p, Texture tex) =>
            ScreenGeometry.FindAll<ReflectionProbe>(true).Any(o => o != null && o != p && !EditorUtility.IsPersistent(o) && (o.bakedTexture == tex || o.customBakedTexture == tex));

        private static string SafeProbeName(string s)
        {
            var invalid = Path.GetInvalidFileNameChars();
            var r = new string(s.Select(c => invalid.Contains(c) || c == ' ' ? '_' : c).ToArray());
            return r.Length == 0 ? "Probe" : r;
        }
    }
}

#endif
