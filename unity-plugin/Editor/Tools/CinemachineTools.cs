// CinemachineTools — manage_cinemachine: Cinemachine 3 (Unity.Cinemachine)
// camera rigs. Presets add the CM3 procedural components (Follow,
// OrbitalFollow, ThirdPersonFollow, HardLockToTarget, SplineDolly,
// PositionComposer for position; RotationComposer, HardLookAt,
// RotateWithFollowTarget for aim; BasicMultiChannelPerlin for noise),
// extensions are added/replaced per pipeline stage, values are written with
// SerializedEdit (case-insensitive paths + aliases like fov / follow /
// priority), and blends live on the brain (DefaultBlend) or its custom
// blends asset (created under the authoring root when missing).
//
// Cinemachine 3.x (registry) and the Unity 6.6+ built-in 6.x package share
// the API (UNITY_MCP_HAS_CINEMACHINE). Cinemachine 2.x (namespace
// "Cinemachine") answers NOT_SUPPORTED with an upgrade hint.

#if UNITY_EDITOR

using System;
using System.Collections.Generic;
using System.Linq;

using UnityEditor;

using UnityEngine;
#if UNITY_MCP_HAS_CINEMACHINE
using Unity.Cinemachine;
#if UNITY_MCP_HAS_SPLINES
using UnityEngine.Splines;
#endif
#endif

namespace UnityMCP
{
    internal static class CinemachineTools
    {
        internal const string PackageName = "com.unity.cinemachine";
        internal const string AnyCamera = "**ANY CAMERA**";
        internal static readonly string[] Actions = { "status", "list", "setup_brain", "create_camera", "get", "set", "add_component", "add_extension", "remove_component", "set_priority", "activate", "set_blend", "impulse" };
        internal static readonly string[] CameraPresets = { "follow", "third_person", "first_person", "orbital", "dolly", "fixed", "look_at", "2d_follow" };
        internal static readonly string[] BlendStyles = { "Cut", "EaseInOut", "EaseIn", "EaseOut", "HardIn", "HardOut", "Linear", "Custom" };

        [MCPTool("manage_cinemachine", Tags = new[] { "cameras" },
            Description = "Rig Cinemachine cameras. Requires v3 or Unity 6.6+ built-in. Undo supported. Preview with dryRun. Impulses need Play Mode.",
            Details = "Cinemachine 3 camera rigs (com.unity.cinemachine 3.x / Unity 6.6+ built-in; 2.x answers NOT_SUPPORTED). Actions: status, list, setup_brain, create_camera (presets follow|third_person|first_person|orbital|dolly|fixed|look_at|2d_follow), " +
            "get / set (SerializedEdit on a camera, component or brain), add_component / add_extension / remove_component, set_priority, activate (make it live), set_blend (default or custom blends), impulse (play mode). " +
            "Mutations are one Ctrl+Z step; create_camera/set/add_component support dryRun." + "\n\n" +
                "status: package + brains. list: every CinemachineCamera with priority, live state, follow/lookAt and its body/aim/noise/extensions. " +
            "setup_brain {camera?, style?, time?}: ensure a CinemachineBrain on the main camera (created when the scene has none). " +
            "create_camera {preset follow|third_person|first_person|orbital|dolly|fixed|look_at|2d_follow, name, follow, lookAt, priority, lens:{fov,near,far,orthoSize,dutch}, offset, distance, noise, points (dolly track), input (orbital mouse/gamepad orbit), position, rotation, parent}: CinemachineCamera + the matching components (brain ensured). " +
            "get {target}: all CM components and settings (or a brain's state). set {target, component?, properties}: SerializedEdit on the camera (default) or one of its components ('Follow', 'CinemachineRotationComposer' …); case-insensitive paths, aliases fov/near/far/orthoSize/dutch/follow/lookAt/priority; on a brain: style/time/defaultBlend. " +
            "add_component|add_extension {target, type, properties?}: procedural components replace the one in the same stage (Body/Aim/Noise), extensions (CinemachineConfiner3D/2D, CinemachineDeoccluder, CinemachineDecollider, CinemachineImpulseListener, CinemachineFollowZoom, CinemachineGroupFraming, CinemachineRecomposer, CinemachineCameraOffset …) are added; remove_component {target, type}. " +
            "set_priority {target, priority}; activate {target}: raise its priority above every other camera so it goes live (edit mode: the brain snaps to it). " +
            "set_blend {style, time, from?, to?, curve?}: without from/to sets the brain's default blend; with them writes a custom blend (camera names or '*' for any) into the brain's CinemachineBlenderSettings asset (created under the authoring root when missing). " +
            "impulse {source, force?, velocity?}: fire a CinemachineImpulseSource (play mode; cameras need a CinemachineImpulseListener).")]
        [MCPParam("action", Required = true, EnumValues = new[] { "status", "list", "setup_brain", "create_camera", "get", "set", "add_component", "add_extension", "remove_component", "set_priority", "activate", "set_blend", "impulse" })]
        [MCPParam("target", Description = "CinemachineCamera or brain camera for get/set")]
        [MCPParam("preset", EnumValues = new[] { "follow", "third_person", "first_person", "orbital", "dolly", "fixed", "look_at", "2d_follow" }, Description = "Default follow")]
        [MCPParam("name", Description = "Default CM <preset>")]
        [MCPParam("follow", Description = "Tracking handle")]
        [MCPParam("lookAt", Description = "Aim handle (follow)")]
        [MCPParam("priority", Type = "number", Description = "Higher wins")]
        [MCPParam("lens", Type = "object", Description = "{fov,near,far,orthoSize,dutch}")]
        [MCPParam("offset", Type = "array", ItemType = "number", Description = "Follow, shoulder or target [x,y,z]")]
        [MCPParam("distance", Type = "number", Description = "Third-person, orbital or 2D")]
        [MCPParam("noise", Description = "Noise profile name/asset")]
        [MCPParam("points", Type = "array", Description = "Dolly [[x,y,z],...] (10 m line)")]
        [MCPParam("input", Type = "boolean", Description = "Enable orbital/first-person input")]
        [MCPParam("position", Type = "array", ItemType = "number", Description = "Initial [x,y,z]")]
        [MCPParam("rotation", Type = "array", ItemType = "number", Description = "Initial Euler [x,y,z]")]
        [MCPParam("parent", Description = "Parent handle")]
        [MCPParam("component", Description = "Set camera (default), brain or component by type")]
        [MCPParam("type", Description = "Component/extension type, e.g. Confiner3D")]
        [MCPParam("properties", Type = "object", Description = "Set/add {fieldPath:value}, create {component:{field:value}}")]
        [MCPParam("camera", Description = "Setup brain (Camera.main)")]
        [MCPParam("brain", Description = "Blend/activate camera (first)")]
        [MCPParam("from", Description = "Outgoing camera name, * any")]
        [MCPParam("to", Description = "Incoming camera name, * any")]
        [MCPParam("style", EnumValues = new[] { "Cut", "EaseInOut", "EaseIn", "EaseOut", "HardIn", "HardOut", "Linear", "Custom" }, Description = "Blend")]
        [MCPParam("time", Type = "number", Description = "Blend seconds")]
        [MCPParam("curve", JsonSchema = @"{""type"":[""string"",""array"",""object""],""description"":""set_blend style Custom: blend curve (key list [[t,v],…] or preset name).""}")]
        [MCPParam("blendsPath", Description = "New custom blends path under authoring root")]
        [MCPParam("source", Description = "Impulse source object")]
        [MCPParam("force", Type = "number", Description = "Impulse (source velocity)")]
        [MCPParam("velocity", Type = "array", ItemType = "number", Description = "Impulse [x,y,z] overrides force")]
        [MCPParam("dryRun", Type = "boolean", Description = "Preview create_camera/set/add_component")]
        internal static object ManageCinemachine(Dictionary<string, object> args)
        {
            if (ToolRegistry.RequireObjectArgs(args, "properties") is Dictionary<string, object> notAnObject) return notAnObject;
            var action = ToolRegistry.GetString(args, "action");
            if (action == "add_extension") action = "add_component";
            if (!Actions.Contains(action)) return EffectsCommon.UnknownChoice("action", action, Actions);
#if UNITY_MCP_HAS_CINEMACHINE
            try
            {
                var result = Dispatch(action, args);
                if (Application.isPlaying && result is Dictionary<string, object> d && !d.ContainsKey("error") && !d.ContainsKey("dryRun") && MutatingActions.Contains(action))
                {
                    d["playModeNote"] = action == "activate" || action == "set_priority"
                        ? "Play mode: the brain blends to the new live camera from the next frame; scene changes made in play mode revert when it stops."
                        : "Play mode: scene changes revert when play mode stops (asset writes such as the blends asset persist).";
                }
                return result;
            }
            catch (Exception ex)
            {
                return ToolError.Make(ToolErrorCodes.ToolException, $"manage_cinemachine {action} failed: {ex.Message}");
            }
#elif UNITY_MCP_HAS_CINEMACHINE2
            return ToolError.NotSupported("Cinemachine 2.x is installed; manage_cinemachine targets the Cinemachine 3 API (Unity.Cinemachine: CinemachineCamera, CinemachineFollow …).",
                "Upgrade with manage_packages add com.unity.cinemachine@3.1.7 (read Unity's Cinemachine 2→3 upgrade guide first), or edit CM2 components with manage_gameobject set_properties.");
#else
            if (action == "status")
                return new Dictionary<string, object> { { "installed", false }, { "package", PackageName }, { "hint", NotInstalledHint } };
            return ToolError.NotSupported("Cinemachine is not installed (com.unity.cinemachine).", NotInstalledHint);
#endif
        }

#if UNITY_MCP_HAS_CINEMACHINE
        private static readonly HashSet<string> MutatingActions = new HashSet<string>
        {
            "setup_brain", "create_camera", "set", "add_component", "remove_component", "set_priority", "activate", "set_blend"
        };

        private static object Dispatch(string action, Dictionary<string, object> args)
        {
            switch (action)
            {
                case "status": return Status();
                case "list": return List();
                case "setup_brain": return SetupBrainAction(args);
                case "create_camera": return CreateCamera(args);
                case "get": return Get(args);
                case "set": return Set(args);
                case "add_component": return AddComponent(args);
                case "remove_component": return RemoveComponent(args);
                case "set_priority": return SetPriority(args, activate: false);
                case "activate": return SetPriority(args, activate: true);
                case "set_blend": return SetBlend(args);
                case "impulse": return Impulse(args);
            }
            return EffectsCommon.UnknownChoice("action", action, Actions);
        }
#endif

        internal const string NotInstalledHint = "Install it with manage_packages add com.unity.cinemachine (3.x; Unity 6.6+ ships it as a built-in package). Plain cameras: manage_gameobject on the Camera component, manage_scene_view to look through / frame.";

#if UNITY_MCP_HAS_CINEMACHINE

        // ── discovery ─────────────────────────────────────────────────

        private static IEnumerable<T> SceneObjects<T>() where T : Component =>
            Resources.FindObjectsOfTypeAll<T>().Where(c => c != null && !EditorUtility.IsPersistent(c) && c.gameObject.scene.IsValid() && (c.hideFlags & HideFlags.HideInHierarchy) == 0);

        private static List<CinemachineVirtualCameraBase> AllCameras() => SceneObjects<CinemachineVirtualCameraBase>().ToList();

        private static List<CinemachineBrain> AllBrains() => SceneObjects<CinemachineBrain>().ToList();

        private static object Status()
        {
            var info = UnityEditor.PackageManager.PackageInfo.FindForAssetPath("Packages/" + PackageName);
            return new Dictionary<string, object>
            {
                { "installed", true },
                { "package", PackageName },
                { "version", info?.version },
                { "api", "Cinemachine 3 (Unity.Cinemachine)" },
                { "brains", AllBrains().Select(b => (object)BrainSummary(b)).ToList() },
                { "cameraCount", AllCameras().Count },
                { "presets", CameraPresets.Cast<object>().ToList() }
            };
        }

        private static Dictionary<string, object> BrainSummary(CinemachineBrain b)
        {
            var d = new Dictionary<string, object>
            {
                { "object", ObjectRefResolver.Describe(b.gameObject) },
                { "defaultBlend", BlendJson(b.DefaultBlend) },
                { "customBlends", b.CustomBlends != null ? AssetDatabase.GetAssetPath(b.CustomBlends) : null },
                { "updateMethod", b.UpdateMethod.ToString() }
            };
            var live = b.ActiveVirtualCamera as CinemachineVirtualCameraBase;
            d["liveCamera"] = live != null ? ObjectRefResolver.HierarchyPath(live.gameObject) : null;
            d["isBlending"] = b.IsBlending;
            if (b.IsBlending && b.ActiveBlend != null) d["blend"] = b.ActiveBlend.Description;
            return d;
        }

        private static Dictionary<string, object> BlendJson(CinemachineBlendDefinition def)
        {
            var d = new Dictionary<string, object> { { "style", def.Style.ToString() }, { "time", Math.Round(def.Time, 4) } };
            if (def.Style == CinemachineBlendDefinition.Styles.Custom && def.CustomCurve != null) d["curve"] = CurveValues.CurveToJson(def.CustomCurve);
            return d;
        }

        private static object List()
        {
            var cams = AllCameras();
            var items = cams
                .OrderByDescending(c => (int)c.Priority)
                .Select(c => (object)CameraSummary(c))
                .ToList();
            return new Dictionary<string, object>
            {
                { "cameras", items },
                { "count", items.Count },
                { "brains", AllBrains().Select(b => (object)BrainSummary(b)).ToList() }
            };
        }

        private static Dictionary<string, object> CameraSummary(CinemachineVirtualCameraBase c)
        {
            var d = new Dictionary<string, object>
            {
                { "name", c.Name },
                { "object", ObjectRefResolver.Describe(c.gameObject) },
                { "type", c.GetType().Name },
                { "priority", (int)c.Priority },
                { "priorityEnabled", c.Priority.Enabled },
                { "enabled", c.isActiveAndEnabled },
                { "isLive", c.isActiveAndEnabled && CinemachineCore.IsLive(c) },
                { "follow", c.Follow != null ? ObjectRefResolver.HierarchyPath(c.Follow.gameObject) : null },
                { "lookAt", c.LookAt != null ? ObjectRefResolver.HierarchyPath(c.LookAt.gameObject) : null }
            };
            if (c is CinemachineCamera cm)
            {
                foreach (CinemachineCore.Stage stage in Enum.GetValues(typeof(CinemachineCore.Stage)))
                {
                    var comp = cm.GetCinemachineComponent(stage);
                    if (comp != null) d[stage.ToString().ToLowerInvariant()] = comp.GetType().Name;
                }
            }
            var ext = c.GetComponents<CinemachineExtension>().Select(e => (object)e.GetType().Name).ToList();
            if (ext.Count > 0) d["extensions"] = ext;
            return d;
        }

        // ── brain ─────────────────────────────────────────────────────

        private static CinemachineBrain EnsureBrain(Camera cam, out bool brainAdded, out bool cameraCreated)
        {
            brainAdded = false;
            cameraCreated = false;
            if (cam == null) cam = Camera.main;
            if (cam == null)
            {
                var existing = AllBrains().FirstOrDefault();
                if (existing != null) return existing;
                var go = new GameObject("Main Camera") { tag = "MainCamera" };
                cam = go.AddComponent<Camera>();
                go.AddComponent<AudioListener>();
                go.transform.position = new Vector3(0f, 1f, -10f);
                Undo.RegisterCreatedObjectUndo(go, "MCP create Main Camera");
                cameraCreated = true;
            }
            var brain = cam.GetComponent<CinemachineBrain>();
            if (brain == null)
            {
                brain = Undo.AddComponent<CinemachineBrain>(cam.gameObject);
                brainAdded = true;
            }
            return brain;
        }

        private static bool TryBlend(Dictionary<string, object> args, CinemachineBlendDefinition current, out CinemachineBlendDefinition def, out bool changed, out Dictionary<string, object> error)
        {
            def = current;
            changed = false;
            error = null;
            var style = ToolRegistry.GetString(args, "style");
            if (!string.IsNullOrEmpty(style))
            {
                var hit = BlendStyles.FirstOrDefault(s => string.Equals(s, style.Replace("_", "").Replace(" ", ""), StringComparison.OrdinalIgnoreCase));
                if (hit == null) { error = EffectsCommon.UnknownChoice("blend style", style, BlendStyles); return false; }
                def.Style = (CinemachineBlendDefinition.Styles)Enum.Parse(typeof(CinemachineBlendDefinition.Styles), hit);
                changed = true;
            }
            if (args.ContainsKey("time") && args["time"] != null)
            {
                var t = ToolRegistry.GetFloat(args, "time", def.Time);
                if (t < 0f) { error = ToolError.InvalidArgs("time must be >= 0."); return false; }
                def.Time = t;
                changed = true;
            }
            if (args.TryGetValue("curve", out var curveRaw) && curveRaw != null)
            {
                if (!CurveValues.TryParseCurve(curveRaw, out var curve, out var ce)) { error = ToolError.InvalidArgs("curve: " + ce); return false; }
                def.CustomCurve = curve;
                if (string.IsNullOrEmpty(style)) def.Style = CinemachineBlendDefinition.Styles.Custom;
                changed = true;
            }
            return true;
        }

        private static object SetupBrainAction(Dictionary<string, object> args)
        {
            Camera cam = null;
            if (args.TryGetValue("camera", out var camRaw) && camRaw != null && !(camRaw is string cs && cs.Length == 0))
            {
                var go = EffectsCommon.ResolveGameObject(camRaw, "camera", out var err);
                if (go == null) return err;
                cam = go.GetComponent<Camera>();
                if (cam == null) return ToolError.InvalidArgs($"'{go.name}' has no Camera component.");
            }
            // Validate the blend arguments before anything is added to the scene.
            if (!TryBlend(args, new CinemachineBlendDefinition(CinemachineBlendDefinition.Styles.EaseInOut, 2f), out _, out _, out var preError)) return preError;
            using (new AuthoringUndoScope("MCP setup Cinemachine brain"))
            {
                var brain = EnsureBrain(cam, out var added, out var created);
                if (!TryBlend(args, brain.DefaultBlend, out var def, out var changed, out var blendError)) return blendError;
                if (changed)
                {
                    Undo.RecordObject(brain, "MCP set default blend");
                    brain.DefaultBlend = def;
                }
                var result = BrainSummary(brain);
                result["brainAdded"] = added;
                result["cameraCreated"] = created;
                return result;
            }
        }

        // ── create_camera ─────────────────────────────────────────────

        private static Transform OptionalTransform(Dictionary<string, object> args, string key, out Dictionary<string, object> error)
        {
            error = null;
            if (!args.TryGetValue(key, out var raw) || raw == null || (raw is string s && s.Length == 0)) return null;
            var go = EffectsCommon.ResolveGameObject(raw, key, out error);
            return go != null ? go.transform : null;
        }

        private static object CreateCamera(Dictionary<string, object> args)
        {
            var preset = ToolRegistry.GetString(args, "preset", "follow");
            if (string.IsNullOrEmpty(preset)) preset = "follow";
            preset = preset.Trim().ToLowerInvariant().Replace("-", "_").Replace(" ", "_");
            if (preset == "2d" || preset == "follow_2d") preset = "2d_follow";
            if (preset == "thirdperson") preset = "third_person";
            if (preset == "firstperson" || preset == "fps") preset = "first_person";
            if (preset == "freelook" || preset == "orbit") preset = "orbital";
            if (!CameraPresets.Contains(preset)) return EffectsCommon.UnknownChoice("camera preset", preset, CameraPresets);

            var follow = OptionalTransform(args, "follow", out var err);
            if (err != null) return err;
            var lookAt = OptionalTransform(args, "lookAt", out err);
            if (err != null) return err;
            if (!EffectsCommon.TryVector3(args, "offset", out var offset, out err)) return err;
            var distance = args.ContainsKey("distance") && args["distance"] != null ? ToolRegistry.GetFloat(args, "distance", 0f) : (float?)null;
            var needsFollow = preset == "follow" || preset == "third_person" || preset == "first_person" || preset == "orbital" || preset == "2d_follow";
            var warnings = new List<object>();
            if (needsFollow && follow == null) warnings.Add($"preset '{preset}' tracks a target: pass follow (set it later with set {{properties:{{follow: …}}}}).");
            var aimTarget = lookAt ?? (preset == "first_person" || preset == "third_person" ? null : follow);

            NoiseSettings noise = null;
            var noiseName = ToolRegistry.GetString(args, "noise");
            if (!string.IsNullOrEmpty(noiseName))
            {
                noise = FindNoise(noiseName, out var noiseError);
                if (noise == null) return noiseError;
            }

            using (var scope = new AuthoringUndoScope("MCP create Cinemachine camera " + preset))
            {
                var brain = EnsureBrain(null, out var brainAdded, out var cameraCreated);
                Vector3? defaultPosition = null;
                if (follow != null) defaultPosition = follow.position + (offset ?? new Vector3(0f, 3f, -8f));
                var go = EffectsCommon.CreateObject(args, "CM " + preset.Replace('_', ' '), defaultPosition ?? new Vector3(0f, 1f, -10f), out var createError);
                if (go == null) { scope.Revert(); return createError; }
                var cm = Undo.AddComponent<CinemachineCamera>(go);
                var brainCam = brain != null ? brain.OutputCamera : null;
                if (brainCam != null) cm.Lens = LensSettings.FromCamera(brainCam);
                cm.Follow = follow;
                cm.LookAt = aimTarget;
                if (args.ContainsKey("priority") && args["priority"] != null) cm.Priority = ToolRegistry.GetInt(args, "priority", 0);

                var lensProblems = ApplyLens(cm, args);
                if (lensProblems != null) { scope.Revert(); return lensProblems; }

                var trackGo = (GameObject)null;
                switch (preset)
                {
                    case "follow":
                        {
                            var f = Undo.AddComponent<CinemachineFollow>(go);
                            f.FollowOffset = offset ?? new Vector3(0f, 3f, -8f);
                            if (aimTarget != null) Undo.AddComponent<CinemachineRotationComposer>(go);
                            break;
                        }
                    case "third_person":
                        {
                            var t = Undo.AddComponent<CinemachineThirdPersonFollow>(go);
                            if (offset.HasValue) t.ShoulderOffset = offset.Value;
                            if (distance.HasValue) t.CameraDistance = distance.Value;
                            break;
                        }
                    case "first_person":
                        {
                            Undo.AddComponent<CinemachineHardLockToTarget>(go);
                            if (ToolRegistry.GetBool(args, "input"))
                            {
                                Undo.AddComponent<CinemachinePanTilt>(go);
                                Undo.AddComponent<CinemachineInputAxisController>(go);
                            }
                            else Undo.AddComponent<CinemachineRotateWithFollowTarget>(go);
                            break;
                        }
                    case "orbital":
                        {
                            var o = Undo.AddComponent<CinemachineOrbitalFollow>(go);
                            o.OrbitStyle = CinemachineOrbitalFollow.OrbitStyles.Sphere;
                            if (distance.HasValue) o.Radius = distance.Value;
                            if (offset.HasValue) o.TargetOffset = offset.Value;
                            if (aimTarget != null) Undo.AddComponent<CinemachineRotationComposer>(go);
                            if (ToolRegistry.GetBool(args, "input")) Undo.AddComponent<CinemachineInputAxisController>(go);
                            break;
                        }
                    case "dolly":
                        {
#if UNITY_MCP_HAS_SPLINES
                            var dolly = Undo.AddComponent<CinemachineSplineDolly>(go);
                            trackGo = CreateTrack(args, go.name, follow, out var trackError);
                            if (trackGo == null) { scope.Revert(); return trackError; }
                            dolly.Spline = trackGo.GetComponent<SplineContainer>();
                            if (follow != null)
                            {
                                dolly.AutomaticDolly.Enabled = true;
                                dolly.AutomaticDolly.Method = new SplineAutoDolly.NearestPointToTarget();
                            }
                            if (aimTarget != null) Undo.AddComponent<CinemachineRotationComposer>(go);
#else
                            scope.Revert();
                            return ToolError.NotSupported("The dolly preset needs com.unity.splines (a Cinemachine dependency) — it is not resolvable in this project.");
#endif
                            break;
                        }
                    case "look_at":
                        if (aimTarget != null) Undo.AddComponent<CinemachineHardLookAt>(go);
                        else warnings.Add("look_at without lookAt/follow: the camera keeps its rotation until a LookAt target is set.");
                        break;
                    case "fixed":
                        break;
                    case "2d_follow":
                        {
                            var pc = Undo.AddComponent<CinemachinePositionComposer>(go);
                            pc.CameraDistance = distance ?? 10f;
                            if (offset.HasValue) pc.TargetOffset = offset.Value;
                            var lens = cm.Lens;
                            lens.ModeOverride = LensSettings.OverrideModes.Orthographic;
                            if (!(args.TryGetValue("lens", out var l) && l is Dictionary<string, object> ld && (ld.ContainsKey("orthoSize") || ld.ContainsKey("orthographicSize"))))
                                lens.OrthographicSize = 5f;
                            cm.Lens = lens;
                            if (!args.ContainsKey("rotation")) go.transform.rotation = Quaternion.identity;
                            if (brain != null && !brain.LensModeOverride.Enabled)
                            {
                                Undo.RecordObject(brain, "MCP enable lens mode override");
                                var lmo = brain.LensModeOverride;
                                lmo.Enabled = true;
                                lmo.DefaultMode = brainCam != null && brainCam.orthographic ? LensSettings.OverrideModes.Orthographic : LensSettings.OverrideModes.Perspective;
                                brain.LensModeOverride = lmo;
                                warnings.Add("The brain's Lens Mode Override is enabled so this orthographic camera can drive a perspective Main Camera.");
                            }
                            break;
                        }
                }

                if (noise != null)
                {
                    var perlin = Undo.AddComponent<CinemachineBasicMultiChannelPerlin>(go);
                    perlin.NoiseProfile = noise;
                }

                // Optional per-component overrides: {"CinemachineFollow": {...}, "camera": {...}}.
                var changes = new List<object>();
                if (args.TryGetValue("properties", out var rawProps) && rawProps is Dictionary<string, object> perComponent)
                {
                    foreach (var kv in perComponent)
                    {
                        if (!(kv.Value is Dictionary<string, object> props))
                        {
                            scope.Revert();
                            return ToolError.InvalidArgs($"create_camera properties must be {{componentName: {{property: value}}}}; '{kv.Key}' is not an object.");
                        }
                        var comp = FindCmComponent(go, kv.Key, out var compError);
                        if (comp == null) { scope.Revert(); return compError; }
                        var r = ApplyProperties(comp, props, changes, undo: false);
                        if (r != null) { scope.Revert(); return r; }
                    }
                }

                if (MutationGate.IsDryRun(args))
                {
                    var summary = CameraSummary(cm);
                    scope.Revert();
                    return new Dictionary<string, object>
                    {
                        { "dryRun", true }, { "action", "create_camera" },
                        { "would", $"create a '{preset}' CinemachineCamera" + (brainAdded ? " and add a CinemachineBrain to the main camera" : "") + (cameraCreated ? " (creating a Main Camera)" : "") },
                        { "rig", summary }, { "warnings", warnings }, { "note", "Nothing was changed. Re-run without dryRun to apply." }
                    };
                }

                SnapBrain(brain);
                Selection.activeGameObject = go;
                var result = new Dictionary<string, object>
                {
                    { "created", true },
                    { "preset", preset },
                    { "camera", CameraSummary(cm) },
                    { "brain", brain != null ? BrainSummary(brain) : null },
                    { "brainAdded", brainAdded },
                    { "cameraCreated", cameraCreated }
                };
                if (trackGo != null) result["track"] = ObjectRefResolver.Describe(trackGo);
                if (changes.Count > 0) result["changes"] = changes;
                if (warnings.Count > 0) result["warnings"] = warnings;
                return result;
            }
        }

        private static Dictionary<string, object> ApplyLens(CinemachineCamera cm, Dictionary<string, object> args)
        {
            if (!args.TryGetValue("lens", out var raw) || raw == null) return null;
            if (!(raw is Dictionary<string, object> d)) return ToolError.InvalidArgs("lens must be an object {fov, near, far, orthoSize, dutch}.");
            var lens = cm.Lens;
            foreach (var kv in d)
            {
                if (!SerializedEdit.TryDouble(kv.Value, out var v)) return ToolError.InvalidArgs($"lens.{kv.Key} must be a number.");
                switch (kv.Key.ToLowerInvariant())
                {
                    case "fov": case "fieldofview": lens.FieldOfView = Mathf.Clamp((float)v, 1f, 179f); break;
                    case "near": case "nearclipplane": lens.NearClipPlane = (float)v; break;
                    case "far": case "farclipplane": lens.FarClipPlane = (float)v; break;
                    case "orthosize": case "orthographicsize": lens.OrthographicSize = (float)v; break;
                    case "dutch": lens.Dutch = (float)v; break;
                    default:
                        return EffectsCommon.UnknownChoice("lens field", kv.Key, new[] { "fov", "near", "far", "orthoSize", "dutch" });
                }
            }
            cm.Lens = lens;
            return null;
        }

        private static NoiseSettings FindNoise(string name, out Dictionary<string, object> error)
        {
            error = null;
            var direct = AssetDatabase.LoadAssetAtPath<NoiseSettings>(name);
            if (direct != null) return direct;
            var all = AssetDatabase.FindAssets("t:NoiseSettings").Select(g => AssetDatabase.GUIDToAssetPath(g)).Distinct().ToList();
            var key = name.Replace(" ", "_");
            var hit = all.FirstOrDefault(p => string.Equals(System.IO.Path.GetFileNameWithoutExtension(p), key, StringComparison.OrdinalIgnoreCase));
            if (hit != null) return AssetDatabase.LoadAssetAtPath<NoiseSettings>(hit);
            error = EffectsCommon.UnknownChoice("noise profile", name, all.Select(p => System.IO.Path.GetFileNameWithoutExtension(p)));
            return null;
        }

#if UNITY_MCP_HAS_SPLINES
        private static GameObject CreateTrack(Dictionary<string, object> args, string cameraName, Transform follow, out Dictionary<string, object> error)
        {
            error = null;
            var points = new List<Vector3>();
            if (args.TryGetValue("points", out var raw) && raw != null)
            {
                if (!(raw is List<object> list) || list.Count < 2)
                {
                    error = ToolError.InvalidArgs("points expects at least two positions [[x,y,z], …].");
                    return null;
                }
                foreach (var p in list)
                {
                    if (!SerializedEdit.TryVector3(p, Vector3.zero, out var v, out var e)) { error = ToolError.InvalidArgs("points: " + e); return null; }
                    points.Add(v);
                }
            }
            else
            {
                var center = follow != null ? follow.position : Vector3.zero;
                points.Add(center + new Vector3(-5f, 2f, -8f));
                points.Add(center + new Vector3(0f, 2.5f, -9f));
                points.Add(center + new Vector3(5f, 2f, -8f));
            }
            var trackGo = new GameObject(GameObjectUtility.GetUniqueNameForSibling(null, cameraName + " Track"));
            Undo.RegisterCreatedObjectUndo(trackGo, "MCP create dolly track");
            var container = Undo.AddComponent<SplineContainer>(trackGo);
            var spline = container.Spline;
            spline.Clear();
            foreach (var p in points) spline.Add(new BezierKnot(p), TangentMode.AutoSmooth);
            return trackGo;
        }
#endif

        // ── get / set ─────────────────────────────────────────────────

        private static IEnumerable<MonoBehaviour> CmComponents(GameObject go) =>
            go.GetComponents<MonoBehaviour>().Where(c => c != null && (c.GetType().Namespace ?? "").StartsWith("Unity.Cinemachine", StringComparison.Ordinal));

        private static MonoBehaviour FindCmComponent(GameObject go, string name, out Dictionary<string, object> error)
        {
            error = null;
            var comps = CmComponents(go).ToList();
            if (string.IsNullOrEmpty(name) || string.Equals(name, "camera", StringComparison.OrdinalIgnoreCase))
            {
                var cam = comps.FirstOrDefault(c => c is CinemachineVirtualCameraBase) ?? comps.FirstOrDefault(c => c is CinemachineBrain);
                if (cam == null) error = ToolError.Make(ToolErrorCodes.ObjectNotFound, $"'{go.name}' has no CinemachineCamera or CinemachineBrain.", "create_camera makes one; setup_brain adds a brain.", false);
                return cam;
            }
            var n = name.Trim();
            bool Match(MonoBehaviour c)
            {
                var t = c.GetType().Name;
                return string.Equals(t, n, StringComparison.OrdinalIgnoreCase) || string.Equals(t, "Cinemachine" + n, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(c.GetType().FullName, n, StringComparison.OrdinalIgnoreCase);
            }
            var hit = comps.FirstOrDefault(Match);
            if (hit == null && (n.Equals("body", StringComparison.OrdinalIgnoreCase) || n.Equals("aim", StringComparison.OrdinalIgnoreCase) || n.Equals("noise", StringComparison.OrdinalIgnoreCase)))
            {
                var stage = (CinemachineCore.Stage)Enum.Parse(typeof(CinemachineCore.Stage), n, true);
                hit = comps.OfType<CinemachineComponentBase>().FirstOrDefault(c => c.Stage == stage);
            }
            if (hit == null)
            {
                var names = comps.Select(c => c.GetType().Name).ToList();
                var guess = StringSuggest.Closest(n, names.Concat(names.Select(x => x.Replace("Cinemachine", ""))));
                error = ToolError.Make(ToolErrorCodes.ObjectNotFound, $"'{go.name}' has no Cinemachine component '{name}'" + (guess != null ? $" — did you mean '{guess}'?" : "."),
                    "Components present: " + string.Join(", ", names) + ". add_component adds one.", false,
                    new Dictionary<string, object> { { "components", names.Cast<object>().ToList() } });
            }
            return hit;
        }

        private static Dictionary<string, object> Dump(UnityEngine.Object o)
        {
            var so = new SerializedObject(o);
            var d = new Dictionary<string, object>();
            var it = so.GetIterator();
            if (it.NextVisible(true))
            {
                do
                {
                    if (it.name == "m_Script" || it.name == "m_Name") continue;
                    d[it.name] = SerializedEdit.Snapshot(it.Copy());
                } while (it.NextVisible(false));
            }
            return d;
        }

        private static object Get(Dictionary<string, object> args)
        {
            var go = EffectsCommon.ResolveGameObject(args, "target", out var err);
            if (go == null) return err;
            var vcam = go.GetComponent<CinemachineVirtualCameraBase>();
            var brain = go.GetComponent<CinemachineBrain>();
            if (vcam == null && brain == null)
                return ToolError.Make(ToolErrorCodes.ObjectNotFound, $"'{go.name}' has no CinemachineCamera or CinemachineBrain.", "list shows every Cinemachine camera.", false);
            var result = new Dictionary<string, object> { { "object", ObjectRefResolver.Describe(go) } };
            if (vcam != null)
            {
                result["camera"] = CameraSummary(vcam);
                if (vcam is CinemachineCamera cm)
                {
                    result["lens"] = new Dictionary<string, object>
                    {
                        { "fov", Math.Round(cm.Lens.FieldOfView, 3) }, { "orthoSize", Math.Round(cm.Lens.OrthographicSize, 3) },
                        { "near", Math.Round(cm.Lens.NearClipPlane, 4) }, { "far", Math.Round(cm.Lens.FarClipPlane, 2) },
                        { "dutch", Math.Round(cm.Lens.Dutch, 3) }, { "mode", cm.Lens.ModeOverride.ToString() }
                    };
                }
            }
            var components = new List<object>();
            foreach (var c in CmComponents(go))
            {
                var entry = new Dictionary<string, object> { { "type", c.GetType().Name } };
                if (c is CinemachineComponentBase cb) entry["stage"] = cb.Stage.ToString();
                else if (c is CinemachineExtension) entry["stage"] = "Extension";
                entry["enabled"] = c.enabled;
                entry["properties"] = Dump(c);
                components.Add(entry);
            }
            result["components"] = components;
            if (brain != null) result["brain"] = BrainSummary(brain);
            return result;
        }

        private static readonly Dictionary<string, string> CameraAliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "follow", "Target.TrackingTarget" }, { "trackingTarget", "Target.TrackingTarget" }, { "lookAt", "Target.LookAtTarget" },
            { "fov", "Lens.FieldOfView" }, { "fieldOfView", "Lens.FieldOfView" }, { "near", "Lens.NearClipPlane" }, { "far", "Lens.FarClipPlane" },
            { "orthoSize", "Lens.OrthographicSize" }, { "orthographicSize", "Lens.OrthographicSize" }, { "dutch", "Lens.Dutch" }, { "lensMode", "Lens.ModeOverride" }
        };

        private static readonly Dictionary<string, string> BrainAliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "style", "DefaultBlend.Style" }, { "blendStyle", "DefaultBlend.Style" }, { "time", "DefaultBlend.Time" }, { "blendTime", "DefaultBlend.Time" }, { "blend", "DefaultBlend" }
        };

        /// <summary>Exact path → SerializedEdit conventions → case-insensitive segment walk.</summary>
        internal static SerializedProperty FindPropertyLoose(SerializedObject so, string key)
        {
            var p = SerializedEdit.FindProperty(so, key);
            if (p != null) return p;
            var segments = SerializedEdit.NormalizePath(key).Split('.');
            SerializedProperty current = null;
            for (var i = 0; i < segments.Length; i++)
            {
                var seg = segments[i];
                if (seg == "Array" && i + 1 < segments.Length)
                {
                    if (current == null) return null;
                    current = current.FindPropertyRelative("Array." + segments[i + 1]);
                    i++;
                    if (current == null) return null;
                    continue;
                }
                SerializedProperty next = null;
                var it = current == null ? so.GetIterator() : current.Copy();
                var end = current?.GetEndProperty();
                if (it.Next(true))
                {
                    // Next(false) skips grandchildren: every visited property is a direct child.
                    do
                    {
                        if (end != null && SerializedProperty.EqualContents(it, end)) break;
                        if (string.Equals(it.name, seg, StringComparison.OrdinalIgnoreCase) || string.Equals(it.name, "m_" + seg, StringComparison.OrdinalIgnoreCase))
                        {
                            next = it.Copy();
                            break;
                        }
                    } while (it.Next(false));
                }
                if (next == null) return null;
                current = next;
            }
            return current;
        }

        /// <summary>Apply {key: value} to a CM component (or brain). Returns an error dictionary or null.</summary>
        private static Dictionary<string, object> ApplyProperties(MonoBehaviour target, Dictionary<string, object> properties, List<object> changes, bool undo, bool dryRun = false)
        {
            var so = new SerializedObject(target);
            var problems = new List<object>();
            foreach (var kv in properties)
            {
                var key = kv.Key;
                var value = kv.Value;
                if (target is CinemachineVirtualCameraBase && string.Equals(key, "priority", StringComparison.OrdinalIgnoreCase))
                {
                    if (!SerializedEdit.TryLong(value, out var pr)) { problems.Add(new Dictionary<string, object> { { "property", key }, { "error", "priority must be an integer." } }); continue; }
                    var en = so.FindProperty("Priority.Enabled");
                    var val = so.FindProperty("Priority.m_Value");
                    var before = val?.intValue;
                    if (en != null) en.boolValue = true;
                    if (val != null) val.intValue = (int)pr;
                    changes.Add(new Dictionary<string, object> { { "component", target.GetType().Name }, { "property", "priority" }, { "propertyPath", "Priority" }, { "before", before }, { "after", (int)pr } });
                    continue;
                }
                if (target is CinemachineCamera && string.Equals(key, "lookAt", StringComparison.OrdinalIgnoreCase))
                {
                    var custom = so.FindProperty("Target.CustomLookAtTarget");
                    if (custom != null) custom.boolValue = value != null;
                }
                if (target is CinemachineCamera && CameraAliases.TryGetValue(key, out var alias)) key = alias;
                else if (target is CinemachineBrain && BrainAliases.TryGetValue(key, out var balias)) key = balias;
                var prop = FindPropertyLoose(so, key);
                if (prop == null)
                {
                    var problem = SerializedEdit.UnknownProperty(so, kv.Key);
                    var aliases = target is CinemachineCamera ? CameraAliases.Keys.Concat(new[] { "priority" }) : target is CinemachineBrain ? BrainAliases.Keys : Enumerable.Empty<string>();
                    if (!problem.ContainsKey("didYouMean"))
                    {
                        var guess = StringSuggest.Closest(kv.Key, aliases.Concat(SerializedEdit.PropertyPaths(so)));
                        if (guess != null) { problem["didYouMean"] = guess; problem["error"] = $"no property '{kv.Key}' on {target.GetType().Name} — did you mean '{guess}'?"; }
                    }
                    problems.Add(problem);
                    continue;
                }
                var snapshotBefore = SerializedEdit.Snapshot(prop);
                if (!SerializedEdit.TryAssign(prop, value, out var error))
                {
                    problems.Add(new Dictionary<string, object> { { "property", kv.Key }, { "propertyPath", prop.propertyPath }, { "error", error } });
                    continue;
                }
                changes.Add(new Dictionary<string, object> { { "component", target.GetType().Name }, { "property", kv.Key }, { "propertyPath", prop.propertyPath }, { "before", snapshotBefore }, { "after", SerializedEdit.Snapshot(prop) } });
            }
            if (problems.Count > 0)
                return ToolError.Make(ToolErrorCodes.InvalidArgs, $"set on {target.GetType().Name}: nothing was changed — " + SerializedEdit.Summarize(problems),
                    "get lists every component and property.", false, new Dictionary<string, object> { { "propertyProblems", problems } });
            if (dryRun) return null;
            if (undo) so.ApplyModifiedProperties(); else so.ApplyModifiedPropertiesWithoutUndo();
            return null;
        }

        private static object Set(Dictionary<string, object> args)
        {
            var go = EffectsCommon.ResolveGameObject(args, "target", out var err);
            if (go == null) return err;
            var comp = FindCmComponent(go, ToolRegistry.GetString(args, "component"), out var compError);
            if (comp == null) return compError;
            var properties = args.TryGetValue("properties", out var raw) ? raw as Dictionary<string, object> : null;
            if (properties == null || properties.Count == 0) return ToolError.InvalidArgs("properties is required: {property: value}.");
            var changes = new List<object>();
            var dryRun = MutationGate.IsDryRun(args);
            using (new AuthoringUndoScope("MCP set " + comp.GetType().Name))
            {
                var error = ApplyProperties(comp, properties, changes, undo: true, dryRun: dryRun);
                if (error != null) return error;
            }
            if (dryRun)
                return new Dictionary<string, object> { { "dryRun", true }, { "action", "set" }, { "would", $"set {changes.Count} value(s) on {comp.GetType().Name} '{go.name}'" }, { "changes", changes }, { "note", "Nothing was changed. Re-run without dryRun to apply." } };
            SnapBrain(AllBrains().FirstOrDefault());
            return new Dictionary<string, object> { { "set", true }, { "component", comp.GetType().Name }, { "changes", changes }, { "object", ObjectRefResolver.Describe(go) } };
        }

        // ── components ────────────────────────────────────────────────

        /// <summary>Addable CM3 components (the obsolete CM2-compatibility classes are excluded).</summary>
        private static List<Type> CmTypes() =>
            TypeCache.GetTypesDerivedFrom<MonoBehaviour>()
                .Where(t => !t.IsAbstract && !t.ContainsGenericParameters && (t.Namespace ?? "").StartsWith("Unity.Cinemachine", StringComparison.Ordinal) && t.IsPublic
                    && !t.IsDefined(typeof(ObsoleteAttribute), false))
                .ToList();

        private static Type ResolveCmType(string name, out Dictionary<string, object> error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(name)) { error = ToolError.InvalidArgs("type is required (e.g. 'CinemachineConfiner3D', 'Deoccluder', 'RotationComposer')."); return null; }
            var n = name.Trim();
            var types = CmTypes();
            var hit = types.FirstOrDefault(t => string.Equals(t.Name, n, StringComparison.OrdinalIgnoreCase) || string.Equals(t.Name, "Cinemachine" + n, StringComparison.OrdinalIgnoreCase) || string.Equals(t.FullName, n, StringComparison.OrdinalIgnoreCase));
            if (hit != null) return hit;
            var names = types.Select(t => t.Name).OrderBy(x => x).ToList();
            var guess = StringSuggest.Closest(n, names) ?? StringSuggest.Closest("Cinemachine" + n, names);
            error = ToolError.Make(ToolErrorCodes.InvalidArgs, $"Unknown Cinemachine component '{name}'" + (guess != null ? $" — did you mean '{guess}'?" : "."),
                "Components: " + string.Join(", ", names.Where(x => x != "CinemachineBrain")), false,
                guess != null ? new Dictionary<string, object> { { "didYouMean", guess } } : null);
            return null;
        }

        private static object AddComponent(Dictionary<string, object> args)
        {
            var go = EffectsCommon.ResolveGameObject(args, "target", out var err);
            if (go == null) return err;
            var type = ResolveCmType(ToolRegistry.GetString(args, "type"), out var typeError);
            if (type == null) return typeError;
            var needsCamera = typeof(CinemachineComponentBase).IsAssignableFrom(type) || typeof(CinemachineExtension).IsAssignableFrom(type);
            if (needsCamera && go.GetComponent<CinemachineVirtualCameraBase>() == null)
                return ToolError.InvalidArgs($"{type.Name} goes on a CinemachineCamera; '{go.name}' has none.", null, "Target a CinemachineCamera (list shows them) or create_camera first.");
            if (type == typeof(CinemachineBrain))
                return ToolError.InvalidArgs("Use setup_brain to add a CinemachineBrain.");

            var existing = go.GetComponent(type) as MonoBehaviour;
            var properties = args.TryGetValue("properties", out var raw) ? raw as Dictionary<string, object> : null;
            var dryRun = MutationGate.IsDryRun(args);
            var changes = new List<object>();
            var replaced = new List<object>();
            using (var scope = new AuthoringUndoScope("MCP add " + type.Name))
            {
                MonoBehaviour comp = existing;
                var added = false;
                if (comp == null)
                {
                    comp = (MonoBehaviour)Undo.AddComponent(go, type);
                    added = true;
                }
                if (added && comp is CinemachineComponentBase newStage)
                {
                    foreach (var other in go.GetComponents<CinemachineComponentBase>())
                    {
                        if (other == comp || other.Stage != newStage.Stage) continue;
                        replaced.Add(other.GetType().Name);
                        Undo.DestroyObjectImmediate(other);
                    }
                }
                if (properties != null && properties.Count > 0)
                {
                    var e = ApplyProperties(comp, properties, changes, undo: !added, dryRun: false);
                    if (e != null) { scope.Revert(); return e; }
                }
                if (dryRun)
                {
                    scope.Revert();
                    return new Dictionary<string, object>
                    {
                        { "dryRun", true }, { "action", "add_component" },
                        { "would", added ? $"add {type.Name} to '{go.name}'" + (replaced.Count > 0 ? $" replacing {string.Join(", ", replaced)}" : "") : $"update the existing {type.Name}" },
                        { "changes", changes }, { "note", "Nothing was changed. Re-run without dryRun to apply." }
                    };
                }
                SnapBrain(AllBrains().FirstOrDefault());
                var result = new Dictionary<string, object>
                {
                    { "added", added },
                    { "type", type.Name },
                    { "stage", comp is CinemachineComponentBase cb ? cb.Stage.ToString() : comp is CinemachineExtension ? "Extension" : "Other" },
                    { "object", ObjectRefResolver.Describe(go) }
                };
                if (!added) result["note"] = $"'{go.name}' already had a {type.Name}; properties (if any) were applied to it.";
                if (replaced.Count > 0) result["replaced"] = replaced;
                if (changes.Count > 0) result["changes"] = changes;
                if (type == typeof(CinemachineImpulseListener) || type.Name == "CinemachineImpulseSource")
                    result["hint"] = "Impulses: a CinemachineImpulseSource fires (impulse action, play mode) and cameras with a CinemachineImpulseListener shake.";
                return result;
            }
        }

        private static object RemoveComponent(Dictionary<string, object> args)
        {
            var go = EffectsCommon.ResolveGameObject(args, "target", out var err);
            if (go == null) return err;
            var comp = FindCmComponent(go, ToolRegistry.GetString(args, "type"), out var compError);
            if (comp == null) return compError;
            if (comp is CinemachineVirtualCameraBase)
                return ToolError.InvalidArgs("Refusing to remove the camera itself — destroy the GameObject with manage_gameobject instead.");
            var name = comp.GetType().Name;
            if (MutationGate.IsDryRun(args))
                return new Dictionary<string, object> { { "dryRun", true }, { "action", "remove_component" }, { "would", $"remove {name} from '{go.name}'" }, { "note", "Nothing was changed." } };
            using (new AuthoringUndoScope("MCP remove " + name))
                Undo.DestroyObjectImmediate(comp);
            return new Dictionary<string, object> { { "removed", name }, { "object", ObjectRefResolver.Describe(go) } };
        }

        // ── priority / live ───────────────────────────────────────────

        private static void SnapBrain(CinemachineBrain brain)
        {
            if (brain == null || Application.isPlaying || !brain.isActiveAndEnabled) return;
            // ManualUpdate refuses to run unless the brain is in ManualUpdate mode:
            // switch for this one cut, then restore the project's setting.
            var previous = brain.UpdateMethod;
            try
            {
                brain.UpdateMethod = CinemachineBrain.UpdateMethods.ManualUpdate;
                brain.ResetState();
                brain.ManualUpdate();
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[UnityMCP] Cinemachine brain update failed: " + ex.Message);
            }
            finally
            {
                brain.UpdateMethod = previous;
            }
        }

        private static object SetPriority(Dictionary<string, object> args, bool activate)
        {
            var vcam = EffectsCommon.ResolveComponent<CinemachineVirtualCameraBase>(args, "target", "list shows every Cinemachine camera.", out var err);
            if (vcam == null) return err;
            int priority;
            if (activate)
            {
                var others = AllCameras().Where(c => c != vcam && c.isActiveAndEnabled).Select(c => (int)c.Priority).DefaultIfEmpty(0).Max();
                priority = Math.Max((int)vcam.Priority, others + 1);
            }
            else
            {
                if (!args.ContainsKey("priority") || args["priority"] == null) return ToolError.InvalidArgs("priority is required.");
                priority = ToolRegistry.GetInt(args, "priority", 0);
            }
            var before = (int)vcam.Priority;
            using (new AuthoringUndoScope("MCP set Cinemachine priority"))
            {
                Undo.RecordObject(vcam, "MCP set priority");
                vcam.Priority = priority;
                if (activate && !vcam.gameObject.activeSelf)
                {
                    Undo.RecordObject(vcam.gameObject, "MCP activate camera");
                    vcam.gameObject.SetActive(true);
                }
                if (activate && !vcam.enabled) vcam.enabled = true;
                EditorUtility.SetDirty(vcam);
            }
            vcam.Prioritize();
            var brain = AllBrains().FirstOrDefault();
            if (activate) SnapBrain(brain);
            return new Dictionary<string, object>
            {
                { "camera", CameraSummary(vcam) },
                { "before", before },
                { "after", priority },
                { "brain", brain != null ? BrainSummary(brain) : null }
            };
        }

        // ── blends ────────────────────────────────────────────────────

        private static CinemachineBrain ResolveBrain(Dictionary<string, object> args, out Dictionary<string, object> error)
        {
            error = null;
            if (args.TryGetValue("brain", out var raw) && raw != null && !(raw is string s && s.Length == 0))
            {
                var go = EffectsCommon.ResolveGameObject(raw, "brain", out error);
                if (go == null) return null;
                var b = go.GetComponent<CinemachineBrain>();
                if (b == null) error = ToolError.InvalidArgs($"'{go.name}' has no CinemachineBrain.");
                return b;
            }
            var brain = (Camera.main != null ? Camera.main.GetComponent<CinemachineBrain>() : null) ?? AllBrains().FirstOrDefault();
            if (brain == null) error = ToolError.Make(ToolErrorCodes.ObjectNotFound, "No CinemachineBrain in the loaded scenes.", "Call setup_brain first.", false);
            return brain;
        }

        private static string BlendName(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            var t = raw.Trim();
            return t == "*" || t.Equals("any", StringComparison.OrdinalIgnoreCase) || t.Equals("any camera", StringComparison.OrdinalIgnoreCase) || t == AnyCamera ? AnyCamera : t;
        }

        private static object SetBlend(Dictionary<string, object> args)
        {
            var brain = ResolveBrain(args, out var err);
            if (brain == null) return err;
            var from = BlendName(ToolRegistry.GetString(args, "from"));
            var to = BlendName(ToolRegistry.GetString(args, "to"));

            if (from == null && to == null)
            {
                if (!TryBlend(args, brain.DefaultBlend, out var def, out var changed, out var be)) return be;
                if (!changed) return ToolError.InvalidArgs("Pass style and/or time (and from/to for a custom blend).");
                var before = BlendJson(brain.DefaultBlend);
                using (new AuthoringUndoScope("MCP set default blend"))
                {
                    Undo.RecordObject(brain, "MCP set default blend");
                    brain.DefaultBlend = def;
                    EditorUtility.SetDirty(brain);
                }
                return new Dictionary<string, object> { { "defaultBlend", BlendJson(brain.DefaultBlend) }, { "before", before }, { "brain", ObjectRefResolver.Describe(brain.gameObject) } };
            }
            if (from == null || to == null) return ToolError.InvalidArgs("A custom blend needs both from and to (camera names, or '*' for any camera).");

            var warnings = new List<object>();
            var names = AllCameras().Select(c => c.Name).ToList();
            foreach (var n in new[] { from, to })
                if (n != AnyCamera && !names.Contains(n))
                {
                    var guess = StringSuggest.Closest(n, names);
                    warnings.Add($"no Cinemachine camera named '{n}' in the loaded scenes" + (guess != null ? $" (did you mean '{guess}'?)" : "") + " — blends match by camera name.");
                }

            var asset = brain.CustomBlends;
            string createdPath = null;
            string newAssetPath = null;
            if (asset == null)
            {
                var raw = ToolRegistry.GetString(args, "blendsPath");
                if (string.IsNullOrEmpty(raw))
                {
                    var scene = brain.gameObject.scene.name;
                    raw = $"Cinemachine/{(string.IsNullOrEmpty(scene) ? "Scene" : scene)}_Blends.asset";
                }
                if (!AuthoringAssets.TryResolveNewAssetPath(raw, ".asset", "blendsPath", out var assetPath, out var pathError)) return pathError;
                var existingAsset = AssetDatabase.LoadAssetAtPath<CinemachineBlenderSettings>(assetPath);
                if (existingAsset != null) asset = existingAsset;
                else
                {
                    if (AuthoringAssets.Exists(assetPath)) return AuthoringAssets.ExistsError(assetPath, "blendsPath", "it is not a CinemachineBlenderSettings asset");
                    newAssetPath = assetPath;
                }
            }

            // Validate the blend BEFORE the blends asset is written.
            var blends = (asset != null ? asset.CustomBlends ?? new CinemachineBlenderSettings.CustomBlend[0] : new CinemachineBlenderSettings.CustomBlend[0]).ToList();
            var index = blends.FindIndex(b => b.From == from && b.To == to);
            var current = index >= 0 ? blends[index].Blend : new CinemachineBlendDefinition(CinemachineBlendDefinition.Styles.EaseInOut, 2f);
            if (!TryBlend(args, current, out var blend, out _, out var blendError)) return blendError;

            if (newAssetPath != null)
            {
                if (!AuthoringAssets.EnsureParentFolders(newAssetPath, out var folderError)) return ToolError.Make(ToolErrorCodes.ToolError, folderError);
                asset = ScriptableObject.CreateInstance<CinemachineBlenderSettings>();
                asset.CustomBlends = new CinemachineBlenderSettings.CustomBlend[0];
                AssetDatabase.CreateAsset(asset, newAssetPath);
                createdPath = newAssetPath;
            }
            using (new AuthoringUndoScope("MCP set custom blend"))
            {
                Undo.RecordObject(asset, "MCP set custom blend");
                var entry = new CinemachineBlenderSettings.CustomBlend { From = from, To = to, Blend = blend };
                if (index >= 0) blends[index] = entry; else blends.Add(entry);
                asset.CustomBlends = blends.ToArray();
                EditorUtility.SetDirty(asset);
                if (brain.CustomBlends != asset)
                {
                    Undo.RecordObject(brain, "MCP assign custom blends");
                    brain.CustomBlends = asset;
                    EditorUtility.SetDirty(brain);
                }
            }
            AssetDatabase.SaveAssetIfDirty(asset);
            var result = new Dictionary<string, object>
            {
                { "blendsAsset", AssetDatabase.GetAssetPath(asset) },
                { "from", from },
                { "to", to },
                { "blend", BlendJson(blend) },
                { "updated", index >= 0 },
                { "customBlends", asset.CustomBlends.Select(b => (object)new Dictionary<string, object> { { "from", b.From }, { "to", b.To }, { "blend", BlendJson(b.Blend) } }).ToList() }
            };
            if (createdPath != null) result["createdAssets"] = new List<object> { createdPath };
            if (warnings.Count > 0) result["warnings"] = warnings;
            return result;
        }

        // ── impulse ───────────────────────────────────────────────────

        private static object Impulse(Dictionary<string, object> args)
        {
            var key = args.ContainsKey("source") ? "source" : "target";
            var source = EffectsCommon.ResolveComponent<CinemachineImpulseSource>(args, key, "add_component {target, type:'CinemachineImpulseSource'} first.", out var err);
            if (source == null) return err;
            if (!EffectsCommon.TryVector3(args, "velocity", out var velocity, out err)) return err;
            if (velocity.HasValue) source.GenerateImpulseWithVelocity(velocity.Value);
            else if (args.ContainsKey("force") && args["force"] != null) source.GenerateImpulseWithForce(ToolRegistry.GetFloat(args, "force", 1f));
            else source.GenerateImpulse();
            var listeners = SceneObjects<CinemachineImpulseListener>().Count();
            var result = new Dictionary<string, object>
            {
                { "fired", true },
                { "source", ObjectRefResolver.Describe(source.gameObject) },
                { "listeners", listeners },
                { "playMode", Application.isPlaying }
            };
            if (!Application.isPlaying) result["note"] = "Edit mode: impulses only shake cameras while the game runs — enter play mode to see it.";
            if (listeners == 0) result["warning"] = "No CinemachineImpulseListener in the scene: add_component {target: <camera>, type: 'CinemachineImpulseListener'}.";
            return result;
        }
#endif
    }
}

#endif
